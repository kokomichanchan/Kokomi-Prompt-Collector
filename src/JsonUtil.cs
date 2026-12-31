using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Web.Script.Serialization;

namespace KokomiCollector
{
    public static class JsonUtil
    {
        private static JavaScriptSerializer CreateSerializer()
        {
            var js = new JavaScriptSerializer();
            js.MaxJsonLength = int.MaxValue;
            js.RecursionLimit = 256;
            return js;
        }

        public static string Serialize(object obj)
        {
            return CreateSerializer().Serialize(obj);
        }

        public static object Deserialize(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            return CreateSerializer().DeserializeObject(json);
        }

        public static Dictionary<string, object> ParseDict(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                return Deserialize(json) as Dictionary<string, object>;
            }
            catch
            {
                return null;
            }
        }

        public static List<object> ParseList(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                object o = Deserialize(json);
                if (o is object[]) return new List<object>((object[])o);
                if (o is ArrayList)
                {
                    var al = (ArrayList)o;
                    var list = new List<object>(al.Count);
                    foreach (object x in al) list.Add(x);
                    return list;
                }
                return o as List<object>;
            }
            catch
            {
                return null;
            }
        }

        public static List<string> ParseStringList(string json)
        {
            var res = new List<string>();
            var list = ParseList(json);
            if (list != null)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i] != null)
                    {
                        string s = list[i].ToString();
                        if (!string.IsNullOrEmpty(s)) res.Add(s);
                    }
                }
            }
            return res;
        }

        public static string GetStr(Dictionary<string, object> d, string key, string defVal)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return defVal;
            return v.ToString();
        }

        public static string GetStr(Dictionary<string, object> d, string key)
        {
            return GetStr(d, key, "");
        }

        public static int GetInt(Dictionary<string, object> d, string key, int defVal)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return defVal;
            if (v is int) return (int)v;
            if (v is long) return (int)(long)v;
            if (v is double) return (int)(double)v;
            if (v is decimal) return (int)(decimal)v;
            if (v is bool) return ((bool)v) ? 1 : 0;
            int r;
            if (int.TryParse(v.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out r)) return r;
            double dr;
            if (double.TryParse(v.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out dr)) return (int)Math.Round(dr);
            return defVal;
        }

        public static long GetLong(Dictionary<string, object> d, string key, long defVal)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return defVal;
            if (v is long) return (long)v;
            if (v is int) return (int)v;
            if (v is double) return (long)(double)v;
            if (v is decimal) return (long)(decimal)v;
            long r;
            if (long.TryParse(v.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out r)) return r;
            double dr;
            if (double.TryParse(v.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out dr)) return (long)dr;
            return defVal;
        }

        public static double GetDouble(Dictionary<string, object> d, string key, double defVal)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return defVal;
            if (v is double) return (double)v;
            if (v is float) return (float)v;
            if (v is decimal) return (double)(decimal)v;
            if (v is int) return (int)v;
            if (v is long) return (long)v;
            double r;
            if (double.TryParse(v.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out r)) return r;
            return defVal;
        }

        public static bool GetBool(Dictionary<string, object> d, string key, bool defVal)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return defVal;
            if (v is bool) return (bool)v;
            if (v is int) return (int)v != 0;
            if (v is long) return (long)v != 0;
            string s = v.ToString().Trim().ToLowerInvariant();
            if (s == "true" || s == "1" || s == "yes") return true;
            if (s == "false" || s == "0" || s == "no" || s == "") return false;
            return defVal;
        }

        public static Dictionary<string, object> GetDict(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return null;
            return v as Dictionary<string, object>;
        }

        public static List<object> AsList(object v)
        {
            if (v == null) return null;
            if (v is List<object>) return (List<object>)v;
            if (v is object[]) return new List<object>((object[])v);
            if (v is ArrayList)
            {
                var al = (ArrayList)v;
                var list = new List<object>(al.Count);
                foreach (object x in al) list.Add(x);
                return list;
            }
            if (v is IEnumerable && !(v is string) && !(v is IDictionary))
            {
                var list = new List<object>();
                foreach (object x in (IEnumerable)v) list.Add(x);
                return list;
            }
            return null;
        }

        public static long UnixNow()
        {
            return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
        }

        public static double UnixNowDouble()
        {
            return (DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
        }

        public static DateTime UnixToLocal(long ts)
        {
            return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(ts).ToLocalTime();
        }

        public static long LocalDayStartUnix(int dayOffset)
        {
            DateTime d = DateTime.Now.Date.AddDays(dayOffset);
            return (long)(d.ToUniversalTime() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
        }
    }
}
