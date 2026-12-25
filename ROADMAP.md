# Biggy — Audit Findings and Roadmap

**Audit date:** 2026-12-25 · **Baseline:** `master` @ `226d0d4`
**Scope:** every project in `Biggy.sln` — `Biggy` (library), `Web` (ASP.NET MVC 5
sample), `Biggy.Tasks` (console playground), `Tests` (legacy xUnit 1.9) — plus
`perf-harness/`.

Four audits were run: **code review**, **bugs / data integrity**, **security**,
and **performance**. This document lists what was found, how it was confirmed,
and the plan to address it. Status boxes are updated as work lands.

**Status:** Phases 0–4 are done, plus the Npgsql upgrade from Phase 5. The
harness went from 36 tests to **201, all passing**, and the integration suite
from **9/60 to 64/64** on both databases. An independent review of the changes
then found further defects; those are fixed too (see
[Review of the fixes](#review-of-the-fixes)). What is still open, and why, is in
[Phase 5](#phase-5--open-needs-a-decision-or-a-windows-build).

---

## 1. How findings were verified

The solution targets .NET Framework 4.5 with non-SDK project files, so it cannot
be built or run on Linux/CI. Rather than audit by reading alone, a runnable
safety net was built first:

| Tool | What it proves |
|---|---|
| `perf-harness/Biggy.Integration.Tests` | The Massive data path against **real SQL Server 2022 and PostgreSQL 16**. One provider-independent contract suite, run once per database. |
| `perf-harness/Biggy.*.Characterization` | DB-free unit tests for the mapping code, `BiggyList`, `MassiveList` (pre-existing, 36 tests). |
| `perf-harness/Biggy.Net45.CompileCheck` | Compiles the library sources against the **net45 reference assemblies at C# 5**, with the package versions from `packages.config`, so every change stays source-compatible with the legacy build. |
| `dotnet list package --vulnerable` | The pinned package versions against the NuGet advisory database. |

**Baseline result:** the 36 pre-existing tests passed, but the new integration
suite failed **51 of 60** tests on unmodified code — 29 of 30 on PostgreSQL and
22 of 30 on SQL Server. The failures map one-to-one onto the findings below.

Not verifiable here: the `Web` sample (needs IIS/System.Web) and the legacy
`Tests` project (needs the Windows toolchain). Findings for those are from code
review and are marked *(review)*.

Added while fixing: `perf-harness/Biggy.Samples.CompileCheck` compiles `Web`,
`Tests` and `Biggy.Tasks` against net45 / C# 5 too, so edits to the samples are
at least known to build. They are still **not run**: nothing here has executed
the web sample in IIS or the solution in Visual Studio.

---

## 2. Summary

| Area | Critical | High | Medium | Low |
|---|---:|---:|---:|---:|
| Bugs / data integrity | 4 | 9 | 12 | — |
| Security | 1 | 4 | 4 | — |
| Performance | — | 2 | 5 | 3 |
| Code quality / infrastructure | — | 2 | 5 | 4 |

The five issues that matter most:

1. **`MassiveList.Remove` can delete every row in the table** (BUG-01).
2. **Every single-row `Insert` on SQL Server throws** after committing the row (BUG-02).
3. **The PostgreSQL provider does not work** — insert, find, count and the dynamic finders all fail (BUG-03).
4. **`BiggyDB` returns the same list for every collection name** (BUG-04).
5. **SQL injection through property / form-field names** in `Insert` and `Update` (SEC-01).

---

## 3. Findings

Severity: **C**ritical · **H**igh · **M**edium · **L**ow.
Evidence is an integration test name (`IT:`), or a file reference for review findings.

### 3.1 Bugs and data integrity

| ID | Sev | Finding | Evidence |
|---|---|---|---|
| BUG-01 | C | `DBTable.Delete(null)` builds `DELETE FROM <table>` with no `WHERE`. `MassiveList.Remove` passes whatever `GetPrimaryKey` returns, which is `null` whenever the configured key name does not match the property name exactly (the default is `"id"`; properties are usually `Id`). Result: removing one item empties the table. | IT: `Delete_with_a_null_key_refuses…`, `List_works_when_the_pk_name_differs_in_case…` |
| BUG-02 | C | SQL Server `Insert` runs the `INSERT`, then `SELECT SCOPE_IDENTITY()` as a second command. The second command is a different scope, so it returns `NULL` and the cast throws — after the row was committed. `MassiveList.Add` is therefore broken too. | IT: `Insert_typed_assigns_the_generated_identity` → `Cannot convert type 'System.DBNull' to 'int'` |
| BUG-03 | C | PostgreSQL provider: `Insert` executes a bare `RETURNING …` fragment as its own statement; `Find`, `FirstOrDefault` and the dynamic finders emit `SELECT TOP n` (T-SQL only); `Count` unboxes a `bigint` as `int`. | IT: 29/30 Postgres tests fail |
| BUG-04 | C | `BiggyDB` caches a single `_existing` list. `db.Clowns` and `db.Products` return the same object, so everything is written to the first collection's file. | `Biggy/BiggyDB.cs:15` |
| BUG-05 | H | Typed reads (`Query<T>`, `All<T>`, `MassiveList` load) throw `InvalidCastException` on any database `NULL`, including nullable strings. | IT: `Typed_read_maps_a_database_NULL_to_null` |
| BUG-06 | H | `MassiveList.Update` on an item not in the list calls `Model.Insert` and then `Add`, which inserts again: two rows. | `Biggy/MassiveList.cs:85-86`; IT: `List_update_of_an_unknown_item_inserts_exactly_once` |
| BUG-07 | H | `MassiveList` upsert and remove take the key from the *incoming* object. An equal object without a key (the normal upsert case) issues `UPDATE/DELETE … WHERE pk = 0`: memory changes, the database does not. | IT: `List_add_of_an_equal_item_updates_the_database_row`, `List_remove_deletes_the_matching_row_even_without_its_key` |
| BUG-08 | H | Primary-key name matching is case-sensitive in `HasPrimaryKey`, `GetPrimaryKey`, and the insert path, but case-insensitive in the update path and the reader. With a mismatch the identity column is sent in the `INSERT` and SQL Server rejects it. | IT: `Insert_works_when_the_configured_pk_name_differs_in_case…` |
| BUG-09 | H | `Save` / `BuildCommands` treat any object that *has* a key property as an update. A new POCO always has one (value `0`), so `Save(newObject)` runs `UPDATE … WHERE pk = 0` and silently saves nothing. | IT: `Save_inserts_new_objects_and_updates_existing_ones` |
| BUG-10 | H | `BulkInsert` runs each batch in autocommit. A failure in batch *n* leaves batches 1…*n*-1 committed (1,398 of 1,500 rows in the test). An empty list throws `Sequence contains no elements`. | IT: `BulkInsert_is_atomic…`, `BulkInsert_of_an_empty_list…` |
| BUG-11 | H | `BiggyList.SaveAsync` opens the file without truncating, so a shorter payload leaves trailing bytes and invalid JSON. It also encodes with `Encoding.Default`, which is a lossy ANSI code page on .NET Framework. | `Biggy/BiggyList.cs:204-205` |
| BUG-12 | H | `BiggyList.Save` truncates the live file and then writes. A crash, a full disk, or a concurrent save mid-write destroys the only copy of the data. | `Biggy/BiggyList.cs:222` |
| BUG-13 | H | `BiggyList` and `MassiveList` are not thread-safe, yet the README recommends one shared static instance in a web app. Concurrent requests corrupt the list/index or throw "collection was modified". | `README.markdown:66`, `Web/Models/DB.cs` |
| BUG-14 | M | `All()` concatenates `where` and `orderBy` with no separator (`…@0ORDER BY…`) and then runs the result through `string.Format`, so a `{` or `}` in a `where` clause throws. | IT: `All_honours_where_order_and_limit…`, `All_accepts_braces…` |
| BUG-15 | M | Typed reads do no type conversion: an `int` column cannot populate a `long` property, `COUNT(*)` on PostgreSQL cannot populate an `int`, `numeric` cannot populate a `double`. | IT: `Typed_read_converts_between_compatible_numeric_types` |
| BUG-16 | M | `CreateUpdateCommand` skips properties whose value is `null`, so a column can never be set to `NULL` and a cleared field silently keeps its old value. | IT: `Update_typed_persists_changes_including_a_new_null` |
| BUG-17 | M | `RecordToExpando` uses `Add`, so a result set with two columns of the same name (any join) throws. | IT: `Dynamic_read_tolerates_duplicate_column_names` |
| BUG-18 | M | `AddParam` converts every `Guid` to a string, which PostgreSQL rejects for `uuid` columns. | IT: `Guid_values_round_trip` (Postgres) |
| BUG-19 | M | Validation helpers dereference `null` right after reporting it (`ValidatesPresenceOf`, `ValidateIsCurrency`, `ValidatesNumericalityOf`), and `ValidateIsCurrency` uses `decimal.MinValue` as a sentinel. | `Biggy/Massive.cs:570-597` |
| BUG-20 | M | `BiggyList.SetDataDirectory("current")` creates a directory literally named `current` unless the working directory ends in `Debug`/`Release`, and uses a Windows-only `..\..\` path. | `Biggy/BiggyList.cs:70-84` |
| BUG-21 | M | `BiggyList` load returns `null` for an empty file (every later call throws). `InMemory` is honoured by `SaveAsync` but ignored by `Save`, the constructor, and directory creation. | `Biggy/BiggyList.cs:96`, `:202`, `:219` |
| BUG-22 | M | The default name is taken from `GetType().GenericTypeArguments[0]`, which is empty for a subclass such as `class Products : BiggyList<Product>`. | `Biggy/BiggyList.cs:51`, `Biggy/MassiveList.cs:38` |
| BUG-23 | M | `Query` / `Query<T>` / `Scalar` / `Execute` never dispose their commands or readers. | `Biggy/Massive.cs:74-120` |
| BUG-24 | M | Events: `Remove` fires `ItemRemoved`/`Changed` before removing and even when nothing was removed; `Loaded` fires inside the constructor where nobody can be subscribed; `MassiveList.Clear` empties memory before the database call that may fail. | `Biggy/BiggyList.cs:177`, `Biggy/MassiveList.cs:44`, `:118` |
| BUG-25 | M | Every sample `Equals` override casts unconditionally (throws on `null` or another type). `NWProduct.Equals` casts to the wrong class and always throws. | `Tests/Helpers.cs:19`, `Web/Models/*.cs`, `Biggy.Tasks/Program.cs:20` |
| BUG-26 | M | Web sample *(review)*: `Details` has no view (HTTP 500); `Edit`/`Delete` render a `null` model for an unknown SKU; changing the SKU on edit creates a duplicate; `Delete` swallows every exception. | `Web/Controllers/ProductsController.cs` |

### 3.2 Security

| ID | Sev | Finding | Evidence |
|---|---|---|---|
| SEC-01 | C | **SQL injection via column names.** `Insert`/`Update` interpolate dictionary keys into SQL. The API documents passing `Request.Form` directly, so an attacker-chosen form-field *name* becomes SQL. The test payload deleted the table's rows on SQL Server. | IT: `Insert_rejects_a_hostile_column_name…` |
| SEC-02 | H | **Path traversal / arbitrary file write.** `dbName` flows into `Path.Combine(dir, dbName + ".json")` unchecked. `..` escapes the data directory and a rooted name replaces it entirely. | `Biggy/BiggyList.cs:54-56` |
| SEC-03 | H | Web sample *(review)*: data files are written to `~/Data/*.json` inside the web root, where IIS serves them to anyone (`/Data/customers.json`). The README recommends this layout. | `Web/Global.asax.cs:25`, `README.markdown:110` |
| SEC-04 | H | Web sample *(review)*: the `Products` POST actions do not validate the anti-forgery token their views emit (CSRF). | `Web/Controllers/ProductsController.cs:37,57,79` |
| SEC-05 | H | **Vulnerable dependencies** (NuGet advisory database): Newtonsoft.Json 6.0.1/5.0.6 (GHSA-5crp-9r3c-p9vr, high); Npgsql 2.0.14.3 (GHSA-x9vc-6hfv-hg8c, high); Microsoft.Owin / Owin.Security.Cookies 2.0.0 (GHSA-hxrm-9w7p-39cc, GHSA-3rq8-h3gj-r5c6, high); Microsoft.AspNet.Identity.Owin 1.0.0 (GHSA-25c8-p796-jg6r, high); jQuery.Validation 1.11.1 (GHSA-jxwx-85vp-gvwm, high); jQuery 1.10.2 (3 moderate); bootstrap 3.0.0 (7 moderate). | `*/packages.config` |
| SEC-06 | M | Web sample *(review)*: product create/edit/delete require no authentication. Acceptable for a demo, but must be a deliberate choice. | `Web/Controllers/ProductsController.cs` |
| SEC-07 | M | Credentials and developer machine names are committed: `user id=rob;password=password`, `Data Source=XIVMAIN`. | `Biggy.Tasks/App.config:8`, `Tests/App.config:4` |
| SEC-08 | M | Web sample *(review)*: `debug="true"`, no `customErrors`, cookies not `HttpOnly`/`Secure`, version headers exposed, no HTTPS requirement. | `Web/Web.config` |
| SEC-09 | M | Mass assignment: model binding and `Insert(NameValueCollection)` accept any property/column the caller names (for example `CreatedAt`). | `Web/Controllers/ProductsController.cs:38`, `Biggy/Massive.cs:438` |

`where`, `orderBy`, `columns` and the table / key names are raw SQL fragments by
design; they must never carry user input. This is now stated in the API docs.

### 3.3 Performance

Earlier work (`PERF_AUDIT.md`) already landed reflection caching, compiled
accessors, and O(1) membership indexes. These are the remaining items.

| ID | Sev | Finding | Evidence |
|---|---|---|---|
| PERF-01 | H | `ToSingle<T>` matches every property against every column with a culture-aware comparison **for every row**: O(rows × properties × columns). The mapping is identical for all rows of a reader. | `Biggy/Extensions/ObjectExtensions.cs:167-178` |
| PERF-02 | H | `Insert` costs two round trips (insert, then identity fetch). Fixing BUG-02 with a single batched statement halves this. | `Biggy/Massive.cs:447-454` |
| PERF-03 | M | `BulkInsert` commits once per batch and builds a full `ExpandoObject` per row just to read its property values. | `Biggy/Massive.cs:346-373`, `:490-496` |
| PERF-04 | M | `HasPrimaryKey` / `GetPrimaryKey` build a complete `ExpandoObject` of the item to read one property; called per item by `Save`, `MassiveList.Update`, `MassiveList.Remove`. | `Biggy/Massive.cs:48-62` |
| PERF-05 | M | `BiggyList.Update` / `MassiveList.Update` replace an element with `RemoveAt` + `Insert` (two O(n) shifts) instead of an indexed assignment. | `Biggy/BiggyList.cs:116-117` |
| PERF-06 | M | `Save`, `SaveAsync` and load buffer the whole document as a string (and again as a byte array) instead of streaming. | `Biggy/BiggyList.cs:95`, `:203-204` |
| PERF-07 | M | Dynamic `First…`/`Single…`/`Get…` finders drop their row limit and select the whole table. | `Biggy/Massive.cs:670-679` |
| PERF-08 | L | `MassiveList.AddRange` re-reads the entire table to pick up identities. | `Biggy/MassiveList.cs:112-116` |
| PERF-09 | L | `BiggyList.Save` rewrites the whole file on every save (by design; noted in the README). | `Biggy/BiggyList.cs:216` |
| PERF-10 | L | `RecordToExpando` reads each field twice through the indexer. | `Biggy/Extensions/ObjectExtensions.cs:146` |

### 3.4 Code quality and infrastructure

| ID | Sev | Finding |
|---|---|---|
| INF-01 | H | No CI. Nothing builds or tests a change before merge. |
| INF-02 | H | The legacy `Tests` project needs one developer's SQL Server (`XIVMAIN`) and drops/recreates a table in `NORTHWIND` on every test. It cannot run anywhere else. |
| INF-03 | M | The net45 / `packages.config` solution builds only on Windows; the library is unusable from modern .NET. |
| CQ-01 | M | A table can only be opened by connection-string *name* from `App.config`; there is no way to pass a connection string, which also blocks testing. |
| CQ-02 | M | Dead code: unused `fs` field, `catch { throw; }`, unused locals in `BulkInsert`/`Find<T>`, `DescriptorField`, `InMemory`/`DbDirectory` on `MassiveList`, `Web/App_Start/DbConfig.cs`. |
| CQ-03 | M | `JsonExtensions` uses `JavaScriptSerializer`, pulling `System.Web.Extensions` into a data library that already ships Newtonsoft.Json. |
| CQ-04 | M | Culture-sensitive `ToLower()` / `StartsWith` / `EndsWith` on identifiers and file names (wrong under, for example, a Turkish locale). |
| CQ-05 | L | `DBTable.Errors` is a public mutable field shared by all callers of one table instance. |
| CQ-06 | L | Events are untyped `EventHandler`; `BiggyEventArgs.Item` is `dynamic`. |
| CQ-07 | L | README: `SaveAsync()` shown un-awaited; advises storing data in the web root; says nothing about the `Equals`/`GetHashCode` contract. |
| CQ-08 | L | `Web.csproj` references Newtonsoft.Json 6.0.1 while its `packages.config` pins 5.0.6. |

---

## 4. Roadmap

Ordered so that each phase is safe to ship on its own. Every library change must
keep all harness suites green on **both** databases and keep the net45 compile
checks building. CI enforces this on every push and pull request.

### Phase 0 — Safety net ✅
- [x] Integration suite against real SQL Server and PostgreSQL (`Biggy.Integration.Tests`).
- [x] net45 / C# 5 compile check (`Biggy.Net45.CompileCheck`), later extended to the samples (`Biggy.Samples.CompileCheck`).
- [x] CI workflow running all suites with both databases as services (INF-01) — `.github/workflows/ci.yml`. A missing database connection fails the run rather than skipping the tests.

### Phase 1 — Stop data loss and injection ✅
- [x] BUG-01 `Delete(null)` throws; `MassiveList.Remove` deletes by the stored item's key and refuses an item with no key. Deleting everything is `DeleteWhere("")`.
- [x] BUG-02 / PERF-02 single-statement insert that returns the identity (SQL Server).
- [x] BUG-03 PostgreSQL: `RETURNING` insert, `LIMIT`, `Count`.
- [x] BUG-04 `BiggyDB` keeps one list per collection name.
- [x] SEC-01 column names validated before they reach SQL.
- [x] SEC-02 `dbName` validated as a plain file name.
- [x] BUG-11 / BUG-12 atomic, UTF-8 `Save`; `SaveAsync` writes the same way and no longer leaves stale bytes.

### Phase 2 — Correctness ✅
- [x] BUG-05 / BUG-15 `NULL` handling and type conversion in typed reads.
- [x] BUG-06 / BUG-07 `MassiveList` upsert, update and remove use the stored item's key; no double insert.
- [x] BUG-08 case-insensitive primary-key resolution everywhere.
- [x] BUG-09 `Save` inserts objects whose identity key is unset.
- [x] BUG-10 / PERF-03 `BulkInsert` in one transaction; empty list is a no-op.
- [x] BUG-13 thread-safe `BiggyList` and `MassiveList` (lock + snapshot enumeration).
- [x] BUG-14 `All()` clause assembly.
- [x] BUG-16 `Update` can write `NULL`.
- [x] BUG-17 duplicate column names in dynamic reads.
- [x] BUG-18 native `Guid` parameters on PostgreSQL.
- [x] BUG-19 validation helpers.
- [x] BUG-20 / BUG-21 / BUG-22 data directory, empty file, `InMemory`, default naming.
- [x] BUG-23 dispose commands and readers.
- [x] BUG-24 event ordering; `MassiveList.Clear` ordering.
- [x] CQ-01 accept a literal connection string.

### Phase 3 — Performance ✅
- [x] PERF-01 per-reader column map for typed reads.
- [x] PERF-03 `BulkInsert` reads property values through cached accessors.
- [x] PERF-04 direct key access in `HasPrimaryKey` / `GetPrimaryKey`.
- [x] PERF-05 indexed replace in `Update`.
- [x] PERF-06 streamed JSON load and save.
- [x] PERF-07 row limit for single-row dynamic finders.
- [x] PERF-10 single field read in `RecordToExpando`.
- [x] Benchmarks re-run and recorded (below).

Measured with `perf-harness/Biggy.Benchmarks` (net8, 10,000 rows, median of two
runs each, before = `226d0d4`):

| Scenario | Before | After |
|---|---|---|
| Typed read, 4 columns | 7–9 ms | 1.9–2.4 ms |
| Typed read, 20 columns | 139–151 ms | 8.7–9.4 ms |
| Bulk-insert command build | 10.6 ms / 16.0 MB | 4.2 ms / 8.9 MB |
| Primary-key lookup ×10k | 3.8–4.0 ms / 3.8 MB | 1.3 ms / 0.2 MB |
| `BiggyList` load, allocations | 3.0 MB | 1.5 MB |
| `BiggyList.Save` | 10.7–11.0 ms | 12.1–13.4 ms |

`Save` is slightly **slower**: it now writes a temporary file, flushes it to
disk and swaps it in. That is the price of BUG-11 (a crash mid-save used to
leave a truncated file). Load time did not measurably change.

### Phase 4 — Samples, dependencies, hygiene ✅
- [x] BUG-25 safe `Equals` in all sample types (`NWProduct` also compared against the wrong class).
- [x] BUG-26 / SEC-04 / SEC-09 `ProductsController`: anti-forgery, not-found handling, SKU pinning, bind lists, `Details` view.
- [x] SEC-03 web sample stores data under `App_Data`. **Existing deployments:** move `Data\*.json` from the site root to `App_Data\Data\`, or the site starts with empty lists.
- [x] SEC-08 `Web.config` hardening.
- [x] SEC-07 credentials and machine names out of committed config. The old values stay in git history; if that PostgreSQL login was ever real, change its password.
- [x] SEC-05 Newtonsoft.Json 6.0.1 / 5.0.6 → 13.0.4 in all projects (also resolves CQ-08).
- [x] CQ-02 / CQ-03 / CQ-04 dead code, `JsonExtensions`, culture-safe string handling. `MassiveList.InMemory` / `DbDirectory` and `DBTable.DescriptorField` are public, so they were kept (the first two marked `[Obsolete]`) rather than removed.
- [x] CQ-07 README corrected; mass-assignment caution documented on `Insert` / `Update`.

The sample changes compile against net45 but **have not been run** — please
click through Products (list, create, edit, details, delete) once in Visual
Studio.

### Phase 5 — Open: needs a decision or a Windows build
- [x] SEC-05 Npgsql 2.0.14.3 → 4.0.17 (the last line supporting net45; fixes GHSA-x9vc-6hfv-hg8c). Compiles for net45, and the integration suite passes against PostgreSQL 16 with this exact version (CI runs it on every push). It brings five small `System.*` support packages into `Biggy/packages.config`. Not yet confirmed: a package restore and build of `Biggy.sln` in Visual Studio.
- [ ] SEC-05 web stack: Microsoft.Owin 2.0.0, Identity.Owin 1.0.0, jQuery 1.10.2, jQuery.Validation 1.11.1, Bootstrap 3.0.0 all have published advisories. Upgrading them replaces script and style files and changes binding redirects, and needs the site running in a browser to check. **Until then, do not deploy the `Web` sample as it stands.**
- [ ] SEC-06 decide whether the sample's product pages require sign-in. Today anyone can create, edit and delete products.
- [ ] INF-02 retire the legacy `Tests` project in favour of the harness suites, or port it. It now compiles in CI but still needs a SQL Server with a `NORTHWIND` database to run.
- [ ] INF-03 convert `Biggy` to an SDK-style project multi-targeting `net45;netstandard2.0`. Changes how the solution is built and opened, so it wants the owner's go-ahead.
- [ ] PERF-08 return identities from `BulkInsert` (`OUTPUT` / `RETURNING`) instead of reloading. SQL Server does not promise that `OUTPUT` rows come back in insert order, so matching keys to objects needs a design choice.
- [ ] PERF-09 append-only journal or debounced save for `BiggyList`. A change of file format.
- [ ] CQ-05 / CQ-06 typed events and per-call validation errors. Breaking API changes.

### Behaviour changes to be aware of

Fixes that change what existing calling code sees:

| Change | Before |
|---|---|
| `Delete(null)` throws `ArgumentNullException` (use `DeleteWhere` to delete by condition) | Deleted every row |
| `Insert` / `Update` throw `InvalidOperationException` for a property name that is not an identifier. Plain names, `[bracketed]` and `"quoted"` names are accepted | Name was pasted into the SQL |
| `Update` writes `NULL` for every member that is null. An object loaded with only some columns, or bound from a form that posts only some fields, now blanks the rest — pass an object holding just the fields to change | Null members were skipped, so a column could never be set to `NULL` |
| On a table with a database-generated key, `Save` treats a numeric key of `0` (and `Guid.Empty`, `""`) as "not saved yet" and inserts. `Update`, and `MassiveList` for items it already holds, still go by the key as it is | `Save` issued an `UPDATE` for every object that had a key property, so new objects were never inserted |
| `Count(table, where)` adds `WHERE` when the text does not start with it. Text that is not a condition (a table alias, a hint) no longer works there | The text was appended as it stood |
| A decimal or floating-point column value with a fractional part is not converted into an integer property (`InvalidCastException`) | Threw for any decimal |
| `Update(o, null)` throws; `Update<T>` throws if the item's key is unset | Sent an `UPDATE` with a null key, which matched no row and reported nothing |
| `BiggyList` / `BiggyDB` throw `ArgumentException` for a db name containing a path | Wrote outside the data directory |
| `MassiveList.Remove` / `BiggyList.Remove` return `false` and raise no events for an item that is not in the list | Raised `ItemRemoved` anyway |
| Typed reads map `NULL` to `null` / the type's default | Threw `InvalidCastException` |
| `new BiggyDB().Clowns` and `.Dogs` are different lists | Same list |
| `BulkInsert` is all-or-nothing | Rows before a failing batch stayed |
| Enumerating a list gives a snapshot | Could throw if the list changed mid-loop |
| `new BiggyList<T>()` outside `bin\Debug` / `bin\Release` keeps its file in `<working dir>\Data` | `<working dir>\current`. A file there is still read when `Data` has none; the next save goes to `Data` |
| `inMemory: true` never reads or writes a file | Loaded an existing file, and `Save()` still wrote it |
| `MassiveList.Remove` of an item the list does not hold (by `Equals` or by key) leaves the table alone | Deleted the row with that key |
| `ToJSON()` writes ISO 8601 dates; `FromJSON<object>()` returns a `JObject` | `\/Date(…)\/` and a dictionary (`JavaScriptSerializer`) |

### Review of the fixes

After Phases 0–4 a second reviewer, working only from the diff, was asked to
find defects in the new code. It ran the same probe against the old and new
sources, so a "regression" below is one it reproduced. All of these are fixed
and covered by 35 new tests. 24 of those fail on the code before the fix; the
rest guard races that do not show up on every run:

| Found | Fix |
|---|---|
| Two overlapping `Save` calls could finish in the wrong order and leave an older state on disk (17 of 300 rounds with 8 threads) | Each save takes a numbered snapshot; a writer never replaces a newer one |
| `SaveAsync` saved the list as it was when the write ran, not when it was called | The snapshot is taken at the call |
| `MassiveList.Reload` / `AddRange` and `BiggyList.Reload` read their source outside the lock, so a concurrent change could vanish from memory or a saved item from disk | The read and the swap happen under the same lock as writers |
| `Loaded` handlers were handed the live list | They get a snapshot |
| Column-name validation rejected `[Order]` and `"FirstName"`, the only way to write a reserved-word or case-sensitive column | Delimited names are accepted; they cannot contain their own delimiter |
| A dynamic finder on a column whose name starts with "where" (`WhereFound`) produced broken SQL | The keyword is recognised only as a whole word |
| A row stored under key `0` could not be updated or removed | Explicit updates and stored items go by the key they carry |
| PostgreSQL: a `Guid` compared with a `text` column failed (`text = uuid`) | Guids are sent untyped, so the server uses the column's type — `uuid` and `text` both work |
| `MassiveList` upsert updated the wrong row when the new item equalled a stored one but carried a different key | The stored item's key decides the row |
| `BulkInsert` paired values with columns by position, so records listing the same members in a different order were stored crossed over | Paired by name; records with different members are refused |
| A subclass building its own connection in `CreateConnection` was refused without a connection string | Only refused when the connection has nothing to connect with |
| `BiggyDB` kept failing after a corrupt file was repaired | A failed load is not remembered |
| Two list instances saving the same new file at once: one could fail with "already exists" | Falls back to replacing the file |
| Mapper: enum from a `decimal` column threw; `2.5 → int` rounded silently; `varbinary → string` produced `"System.Byte[]"`; a type with a static property or an indexer could not be mapped at all | Handled; the lossy conversions throw |

Left as they are, on purpose: `DeleteWhere` with a blank condition deletes
every row (as an empty one always did), and `DateTime` ↔ `DateTimeOffset`
columns are not converted into each other.

---

## 5. Status log

| Date | Change |
|---|---|
| 2026-12-25 | Audit completed; roadmap written. Baseline: 36/36 unit, 9/60 integration. |
| 2026-12-25 | Phases 1–3 (database layer): integration 60/60 on SQL Server and PostgreSQL; unit suites 69/69. |
| 2026-12-25 | Phases 1–3 (JSON store): `BiggyList` suite 37/37 (21 of the new tests fail on the old code). 166 tests in total. Benchmarks recorded. |
| 2026-12-25 | Phase 4: sample apps hardened, Newtonsoft.Json 13.0.4, README. Samples compile-checked for net45; not run. |
| 2026-12-25 | CI added and green on the branch. Npgsql 4.0.17: net45 compile + 60/60 integration with that driver. |
| 2026-12-25 | Independent review of the fixes: 14 defects found and fixed, 35 tests added (24 of them fail on the code before the fix; the rest are stress guards). 201 tests, 64/64 integration on both databases and with Npgsql 4.0.17. |
