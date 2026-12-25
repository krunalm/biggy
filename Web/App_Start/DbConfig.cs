using System;
using System.Collections.Generic;
using System.Linq;
using System.Web;
using System.Web.Hosting;
using Web.Models;

namespace Web {
  public class DbConfig {

    // The JSON files go under ~/App_Data (in App_Data\Data). IIS refuses to
    // serve anything in App_Data, so the data cannot be downloaded by URL the
    // way it could from a folder in the web root.
    public static void LoadDb() {
      DB.Load(HostingEnvironment.MapPath("~/App_Data"));
    }

  }
}