using BotLib.Extensions;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace BotLib.Db.Sqlite
{
    public class PersistentParams
    {
        private static readonly object WriteSync = new object();
        private static readonly ConcurrentDictionary<string, string> _cache = new ConcurrentDictionary<string, string>();
        private static SQLiteHelper _db;
        private const string _keyLinkerStr = "#-#";

        static PersistentParams()
        {
            var dbpath = PathEx.DataDir + "params.db";
            _db = new SQLiteHelper(dbpath, new List<Type>
            {
                typeof(ParamItem)
            });
            InitParam();
        }

        private static void InitParam()
        {
            try
            {
                var pms = _db.ReadRecords<ParamItem>(null);
                foreach (var paramItem in pms)
                {
                    _cache[paramItem.Key] = paramItem.Value;
                }
            }
            catch (Exception e)
            {
                Log.Exception(e);
            }
        }

        public static void TrySaveParam(string key, string value)
        {
            try
            {
                lock (WriteSync)
                {
                    string current;
                    if (_cache.TryGetValue(key, out current) && current == value) return;
                    _db.SaveOneRecord(new ParamItem { Key = key, Value = value });
                    _cache[key] = value;
                }
            }
            catch (Exception e)
            {
                Log.Exception(e);
            }
        }

        public static void TrySaveParam<T>(string key, T value)
        {
            var val = Util.SerializeWithTypeName(value);
            TrySaveParam(key, val);
        }

        public static void TrySaveParam2Key<T>(string masterKey, string subKey, T value)
        {
            var serialized = Util.SerializeWithTypeName(value);
            if (ScopedParamRouter.TryWrite(masterKey, subKey, serialized)) return;
            TrySaveParam(GetKey(masterKey, subKey), serialized);
        }

        public static void TrySaveParam(string key, DateTime time)
        {
            TrySaveParam(key, time.Ticks.ToString());
        }

        public static void TrySaveParam(string key, double value)
        {
            TrySaveParam(key, value.ToString());
        }

        public static void TrySaveParam(string key, int value)
        {
            TrySaveParam(key, value.ToString());
        }

        public static void TrySaveParam(string key, long value)
        {
            TrySaveParam(key, value.ToString());
        }

        public static void TrySaveParam(string key, bool value)
        {
            TrySaveParam(key, value.ToString());
        }

        public static void Delete2KeyParamsByMasterKey(string mk)
        {
            DeleteParamsForKeyBeginWith(GetKey(mk, ""));
        }

        private static void DeleteParamsForKeyBeginWith(string keyInit)
        {
            try
            {
                lock (WriteSync)
                {
                    var rows = _db.ReadRecords<ParamItem>(k => k.Key.StartsWith(keyInit));
                    if (rows.Count == 0) return;
                    _db.DeleteInTransaction(rows.ConvertAll<object>(k => k));
                    foreach (var row in rows)
                    {
                        string removed;
                        _cache.TryRemove(row.Key, out removed);
                    }
                }
            }
            catch (Exception e)
            {
                Log.Exception(e);
            }
        }

        public static List<string> GetKeysOf2KeyParamsByMasterKey(string mk)
        {
            string init = GetKey(mk, "");
            return _db.ReadRecords<ParamItem>(k => k.Key.StartsWith(init)).ConvertAll<string>(k => k.Key);
        }

        public static List<string> GetValuesOf2KeyParamsByMasterKey(string mk)
        {
            string init = GetKey(mk, "");
            return _db.ReadRecords<ParamItem>(k => k.Key.StartsWith(init)).ConvertAll<string>(k => k.Value);
        }

        public static Dictionary<string, string> Get2KeyParamsByMasterKey(string mk)
        {
            var rtdict = new Dictionary<string, string>();
            string init = GetKey(mk, "");
            _db.ReadRecords<ParamItem>(k => k.Key.StartsWith(init)).ForEach(item =>
            {
                rtdict[item.Key] = item.Value;
            });
            return rtdict;
        }

        public static void TrySaveParam2Key(string masterKey, string subKey, bool value)
        {
            var raw = value.ToString();
            if (ScopedParamRouter.TryWrite(masterKey, subKey, raw)) return;
            TrySaveParam(GetKey(masterKey, subKey), raw);
        }

        public static void TrySaveParam2Key(string masterKey, string subKey, long value)
        {
            var raw = value.ToString();
            if (ScopedParamRouter.TryWrite(masterKey, subKey, raw)) return;
            TrySaveParam(GetKey(masterKey, subKey), raw);
        }

        public static void TrySaveParam2Key(string masterKey, string subKey, double value)
        {
            var raw = value.ToString();
            if (ScopedParamRouter.TryWrite(masterKey, subKey, raw)) return;
            TrySaveParam(GetKey(masterKey, subKey), raw);
        }

        public static void TrySaveParam2Key(string masterKey, string subKey, int value)
        {
            var raw = value.ToString();
            if (ScopedParamRouter.TryWrite(masterKey, subKey, raw)) return;
            TrySaveParam(GetKey(masterKey, subKey), raw);
        }

        public static void TrySaveParam2Key(string masterKey, string subKey, DateTime value)
        {
            var raw = value.Ticks.ToString();
            if (ScopedParamRouter.TryWrite(masterKey, subKey, raw)) return;
            TrySaveParam(GetKey(masterKey, subKey), raw);
        }

        public static void TrySaveParam2Key(string masterKey, string subKey, string value)
        {
            value = value ?? string.Empty;
            if (ScopedParamRouter.TryWrite(masterKey, subKey, value)) return;
            TrySaveParam(GetKey(masterKey, subKey), value);
        }

        public static string GetParam(string key, string defv = "")
        {
            string value;
            if (_cache.TryGetValue(key, out value))
            {
                defv = value;
            }
            return defv;
        }

        public static T GetParam<T>(string key, T defv)
        {
            string param = GetParam(key, "");
            if (!string.IsNullOrEmpty(param))
            {
                defv = Util.DeserializeWithTypeName<T>(param);
            }
            return defv;
        }

        public static T GetParam2Key<T>(string masterKey, string subKey, T defv)
        {
            string scoped;
            if (ScopedParamRouter.TryRead(masterKey, subKey, out scoped))
            {
                if (!string.IsNullOrEmpty(scoped))
                {
                    defv = Util.DeserializeWithTypeName<T>(scoped);
                }
                return defv;
            }
            return GetParam<T>(GetKey(masterKey, subKey), defv);
        }

        public static int GetParam(string key, int defv = 0)
        {
            string value;
            if (_cache.TryGetValue(key, out value))
            {
                try { defv = Convert.ToInt32(value); }
                catch { }
            }
            return defv;
        }

        public static double GetParam(string key, double defv = 0.0)
        {
            string value;
            if (_cache.TryGetValue(key, out value))
            {
                try { defv = Convert.ToDouble(value); }
                catch { }
            }
            return defv;
        }

        public static DateTime GetParam(string key, DateTime defv)
        {
            string value;
            if (_cache.TryGetValue(key, out value))
            {
                try { defv = new DateTime(Convert.ToInt64(value)); }
                catch { }
            }
            return defv;
        }

        public static long GetParam(string key, long defv)
        {
            string value;
            if (_cache.TryGetValue(key, out value))
            {
                try { defv = Convert.ToInt64(value); }
                catch { }
            }
            return defv;
        }

        public static bool GetParam(string key, bool defv)
        {
            string value;
            if (_cache.TryGetValue(key, out value))
            {
                try { defv = Convert.ToBoolean(value); }
                catch { }
            }
            return defv;
        }

        public static bool GetParam2Key(string masterKey, string subKey, bool defv)
        {
            string scoped;
            if (ScopedParamRouter.TryRead(masterKey, subKey, out scoped))
            {
                bool parsed;
                return bool.TryParse(scoped, out parsed) ? parsed : defv;
            }
            return GetParam(GetKey(masterKey, subKey), defv);
        }

        public static long GetParam2Key(string masterKey, string subKey, long defv)
        {
            string scoped;
            if (ScopedParamRouter.TryRead(masterKey, subKey, out scoped))
            {
                long parsed;
                return long.TryParse(scoped, out parsed) ? parsed : defv;
            }
            return GetParam(GetKey(masterKey, subKey), defv);
        }

        public static DateTime GetParam2Key(string masterKey, string subKey, DateTime defv)
        {
            string scoped;
            if (ScopedParamRouter.TryRead(masterKey, subKey, out scoped))
            {
                long ticks;
                return long.TryParse(scoped, out ticks) ? new DateTime(ticks) : defv;
            }
            return GetParam(GetKey(masterKey, subKey), defv);
        }

        public static double GetParam2Key(string masterKey, string subKey, double defv)
        {
            string scoped;
            if (ScopedParamRouter.TryRead(masterKey, subKey, out scoped))
            {
                double parsed;
                return double.TryParse(scoped, out parsed) ? parsed : defv;
            }
            return GetParam(GetKey(masterKey, subKey), defv);
        }

        public static int GetParam2Key(string masterKey, string subKey, int defv)
        {
            string scoped;
            if (ScopedParamRouter.TryRead(masterKey, subKey, out scoped))
            {
                int parsed;
                return int.TryParse(scoped, out parsed) ? parsed : defv;
            }
            return GetParam(GetKey(masterKey, subKey), defv);
        }

        public static string GetParam2Key(string masterKey, string subKey, string defv)
        {
            string scoped;
            if (ScopedParamRouter.TryRead(masterKey, subKey, out scoped))
            {
                return scoped ?? defv;
            }
            return GetParam(GetKey(masterKey, subKey), defv);
        }

        public static Dictionary<string, string> GetParamsByMasterKeyOf2Key(string masterkey)
        {
            var dict = new Dictionary<string, string>();
            masterkey += _keyLinkerStr;
            int length = masterkey.Length;
            foreach (var kv in _cache)
            {
                if (kv.Key.StartsWith(masterkey))
                {
                    string key = kv.Key.Substring(length);
                    dict[key] = kv.Value;
                }
            }
            return dict;
        }

        private static string GetKey(string masterKey, string subKey)
        {
            return masterKey + _keyLinkerStr + subKey;
        }

        private class ParamItem
        {
            [PrimaryKey]
            public string Key { get; set; }

            public string Value { get; set; }
        }
    }
}
