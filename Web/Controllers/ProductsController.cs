using System;
using System.Collections.Generic;
using System.Linq;
using System.Web;
using System.Web.Mvc;
using Web.Models;

namespace Web.Controllers
{
    public class ProductsController : Controller
    {
        // The SKU is a product's identity. It is always taken from the route,
        // never from posted form fields.
        static Product Find(string sku)
        {
            return DB.Products.FirstOrDefault(x => x.Sku == sku);
        }

        //
        // GET: /Products/
        public ActionResult Index()
        {
          return View(DB.Products);
        }

        //
        // GET: /Products/Details/5
        public ActionResult Details(string id)
        {
            var product = Find(id);
            if (product == null)
            {
                return HttpNotFound();
            }
            return View(product);
        }

        //
        // GET: /Products/Create
        public ActionResult Create()
        {
          return View(new Product());
        }

        //
        // POST: /Products/Create
        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult Create([Bind(Include = "Sku,Name,Price")] Product product)
        {
            if (String.IsNullOrWhiteSpace(product.Sku))
            {
                ModelState.AddModelError("Sku", "A SKU is required.");
            }
            else if (Find(product.Sku) != null)
            {
                ModelState.AddModelError("Sku", "A product with this SKU already exists.");
            }
            if (!ModelState.IsValid)
            {
                return View(product);
            }
            DB.Products.Add(product);
            DB.Products.Save();
            return RedirectToAction("Index");
        }

        //
        // GET: /Products/Edit/5
        public ActionResult Edit(string id)
        {
            var product = Find(id);
            if (product == null)
            {
                return HttpNotFound();
            }
            return View(product);
        }

        //
        // POST: /Products/Edit/5
        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult Edit(string id, [Bind(Include = "Name,Price")] Product p)
        {
            var existing = Find(id);
            if (existing == null)
            {
                return HttpNotFound();
            }
            // Only Name and Price are editable; identity and creation time stay.
            p.Sku = existing.Sku;
            p.CreatedAt = existing.CreatedAt;
            if (!ModelState.IsValid)
            {
                return View(p);
            }
            DB.Products.Update(p);
            DB.Products.Save();
            return RedirectToAction("Index");
        }

        //
        // GET: /Products/Delete/5
        public ActionResult Delete(string id)
        {
            var product = Find(id);
            if (product == null)
            {
                return HttpNotFound();
            }
            return View(product);
        }

        //
        // POST: /Products/Delete/5
        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult Delete(string id, FormCollection form)
        {
            var product = Find(id);
            if (product == null)
            {
                return HttpNotFound();
            }
            DB.Products.Remove(product);
            DB.Products.Save();
            return RedirectToAction("Index");
        }
    }
}
