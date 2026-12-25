using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Newtonsoft.Json;

namespace Biggy.Extensions
{
    public static class JsonExtensions
    {

        public static string ToJSON(this object o)
        {
            return JsonConvert.SerializeObject(o);
        }


        public static T FromJSON<T>(this string json)
        {
            return JsonConvert.DeserializeObject<T>(json);
        }

    }
}
