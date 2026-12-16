using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BotLib.Extensions;

namespace BotLib.Db.Sqlite
{
    public class SQLiteHelper
    {
        private static readonly ConcurrentDictionary<long, WeakReference<SQLiteHelper>> LiveHelpers =
            new ConcurrentDictionary<long, WeakReference<SQLiteHelper>>();
        private static long _nextHelperId;
        private static int _idleSweepRunning;
        private static readonly Timer IdleConnectionReaper = new Timer(
            _ => { SweepIdleConnections(TimeSpan.FromMinutes(10)); },
            null, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(2));

        private string _dbPath;
        private SQLiteConnection _conn;
        private readonly bool _durableWrites;
        private object _synObj = new object();
        private long _lastConnectionAccessUtcTicks;

        // Optional service-level lease lock. Reaping acquires it before the SQLite
        // monitor so a multi-query repository operation cannot be interrupted.
        public object ExternalOperationLock { get; set; }

        public SQLiteHelper(string dbpath, List<Type> initTables = null)
            : this(dbpath, initTables, false)
        {
        }

        public SQLiteHelper(string dbpath, List<Type> initTables, bool durableWrites)
        {
            _dbPath = dbpath;
            _durableWrites = durableWrites;
            var helperId = Interlocked.Increment(ref _nextHelperId);
            LiveHelpers[helperId] = new WeakReference<SQLiteHelper>(this);
            if (initTables != null)
            {
                using (var conn = GetConnection())
                {
                    foreach (Type ty in initTables)
                    {
                        conn.CreateTable(ty, CreateFlags.None);
                    }
                }
            }
        }

        private SQLiteConnection GetConnection()
        {
            Monitor.Enter(_synObj);
            try
            {
                if (_conn == null)
                {
                    var connection = new SQLiteConnection(_dbPath, _synObj, false);
                    if (_durableWrites)
                    {
                        try
                        {
                            var mode = connection.ExecuteScalar<string>("PRAGMA journal_mode=DELETE");
                            if (!string.Equals(mode, "delete", StringComparison.OrdinalIgnoreCase))
                                throw new InvalidOperationException("SQLite did not enable DELETE journaling for a durable connection.");
                            connection.Execute("PRAGMA synchronous=FULL");
                            if (connection.ExecuteScalar<int>("PRAGMA synchronous") != 2)
                                throw new InvalidOperationException("SQLite did not enable FULL synchronization for a durable connection.");
                        }
                        catch
                        {
                            // A failed initialization must not publish a non-durable connection.
                            try { connection.Close(); }
                            catch { }
                            throw;
                        }
                    }
                    else
                    {
                        try { connection.SetPragma(); }
                        catch (Exception e) { Log.Exception(e); }
                    }
                    _conn = connection;
                }
            }
            catch (Exception ex)
            {
                Monitor.Exit(_synObj);
                throw;
            }
            Interlocked.Exchange(ref _lastConnectionAccessUtcTicks, DateTime.UtcNow.Ticks);
            return _conn;
        }

        /// <summary>
        /// True when this helper currently owns an open native SQLite connection.
        /// The monitor is shared with GetConnection so the value is race-safe.
        /// </summary>
        public bool IsConnectionOpen
        {
            get { lock (_synObj) return _conn != null; }
        }

        /// <summary>
        /// Close the cached native handle only after all active operation leases have
        /// released the shared monitor. The helper remains reusable: the next operation
        /// opens a fresh connection to the same database path.
        /// </summary>
        public bool TryCloseIdleConnection(TimeSpan idle)
        {
            // Monitor.TryEnter also succeeds on the thread that owns the active lease.
            if (Monitor.IsEntered(_synObj)) return false;
            if (idle < TimeSpan.Zero) idle = TimeSpan.Zero;
            var externalLock = ExternalOperationLock;
            var externalAcquired = false;
            if (externalLock != null)
            {
                if (!Monitor.TryEnter(externalLock)) return false;
                externalAcquired = true;
            }
            try
            {
                if (!Monitor.TryEnter(_synObj)) return false;
                try
                {
                    var connection = _conn;
                    if (connection == null) return false;
                    var lastAccess = Interlocked.Read(ref _lastConnectionAccessUtcTicks);
                    if (idle > TimeSpan.Zero && lastAccess > 0
                        && DateTime.UtcNow.Ticks - lastAccess < idle.Ticks)
                        return false;

                    // Close(), not Dispose(): shared-lock Dispose() only releases Monitor.
                    connection.Close();
                    _conn = null;
                    Interlocked.Exchange(ref _lastConnectionAccessUtcTicks, 0);
                    return true;
                }
                finally
                {
                    Monitor.Exit(_synObj);
                }
            }
            finally
            {
                if (externalAcquired) Monitor.Exit(externalLock);
            }
        }

        private static int SweepIdleConnections(TimeSpan idle)
        {
            if (Interlocked.Exchange(ref _idleSweepRunning, 1) != 0) return 0;
            var closed = 0;
            try
            {
                foreach (var pair in LiveHelpers.ToArray())
                {
                    SQLiteHelper helper;
                    if (pair.Value == null || !pair.Value.TryGetTarget(out helper))
                    {
                        ((ICollection<KeyValuePair<long, WeakReference<SQLiteHelper>>>)LiveHelpers).Remove(pair);
                        continue;
                    }
                    try
                    {
                        if (helper.TryCloseIdleConnection(idle)) closed++;
                    }
                    catch (Exception ex)
                    {
                        Log.Exception(ex);
                    }
                }
            }
            finally
            {
                Interlocked.Exchange(ref _idleSweepRunning, 0);
            }
            return closed;
        }

        internal static int SweepIdleConnectionsForTesting(TimeSpan idle)
        {
            return SweepIdleConnections(idle);
        }

        internal static void GetConnectionCacheMetrics(out int liveHelperCount, out int openConnectionCount)
        {
            liveHelperCount = 0;
            openConnectionCount = 0;
            foreach (var pair in LiveHelpers.ToArray())
            {
                SQLiteHelper helper;
                if (pair.Value == null || !pair.Value.TryGetTarget(out helper))
                {
                    ((ICollection<KeyValuePair<long, WeakReference<SQLiteHelper>>>)LiveHelpers).Remove(pair);
                    continue;
                }
                liveHelperCount++;
                if (helper.IsConnectionOpen) openConnectionCount++;
            }
        }

        public void SaveOneRecord(object obj)
        {
            using (var conn = GetConnection())
            {
                conn.InsertOrReplace(obj, obj.GetType());
            }
        }

        public void SaveRecordsInTransaction(List<object> olist)
        {
            using (var conn = GetConnection())
            {
                conn.RunInTransaction(() =>
                {
                    foreach (var obj in olist)
                    {
                        conn.InsertOrReplace(obj);
                    }
                });
            }
        }

        // Security-sensitive callers must distinguish a missing row from a failed read.
        public T ReadOneRecordStrict<T>(Expression<Func<T, bool>> predicate) where T : new()
        {
            using (var conn = GetConnection())
            {
                return conn.Table<T>().Where(predicate).FirstOrDefaultStrict();
            }
        }

        public T ReadOneRecord<T>(Expression<Func<T, bool>> predicate) where T : new()
        {
            T t;
            using (var conn = GetConnection())
            {
                try
                {
                    t = conn.Table<T>().Where(predicate).FirstOrDefault();
                }
                catch (Exception e)
                {
                    Log.Exception(e);
                    t = default(T);
                }
            }
            return t;
        }

        public object ReadOneRecordByPropertyValue(Type type, string propName, object value)
        {
            object et = null;
            using (var conn = GetConnection())
            {
                var map = new TableMapping(type, CreateFlags.None);
                var sql = string.Format("select * from {0} where {1}={2}", type.Name, propName, SQLiteHelper.GetSqlStr(value));
                var ets = conn.Query(map, sql, new object[0]);
                if (ets != null && ets.Count > 0)
                {
                    et = ets[0];
                }
            }
            return et;
        }

        public object ReadOneRecordByPropertyValue(Type type, Dictionary<string, object> dict)
        {
            var ets = ReadMultiRecordByPropertyValue(type, dict, 1);
            return (ets != null && ets.Count > 0) ? ets[0] : null;
        }

        public List<T> ReadMultiRecordByPropertyValue<T>(string propName, string value)
        {
            var dict = new Dictionary<string, object>();
            dict[propName] = value;
            return ReadMultiRecordByPropertyValue(typeof(T), dict, 0).ConvertAll<T>((object x) => (T)((object)x));
        }

        public List<object> ReadMultiRecordByPropertyValue(Type type, Dictionary<string, object> dict, int limits = 0)
        {
            using (var conn = GetConnection())
            {
                var map = new TableMapping(type, CreateFlags.None);
                var sql = string.Format("select * from {0}", type.Name);
                if (dict != null && dict.Count > 0)
                {
                    sql += " where ";
                    foreach (var kv in dict)
                    {
                        sql = string.Concat(sql,kv.Key,"=",SQLiteHelper.GetSqlStr(kv.Value)," and ");
                    }
                    sql = sql.xSlice(0, 5);
                }
                if (limits > 0)
                {
                    sql = sql + " limit 0," + limits;
                }
                return conn.Query(map, sql, new object[0]);
            }
        }

        public int Delete(object obj)
        {
            int rt = 0;
            if (obj != null)
            {
                using (var conn = GetConnection())
                {
                    rt = conn.Delete(obj);
                }
            }
            return rt;
        }

        public int Execute(string sql, params object[] args)
        {
            int rt = 0;
            if (!string.IsNullOrEmpty(sql))
            {
                using (var conn = GetConnection())
                {
                    rt = conn.Execute(sql,args);
                }
            }
            return rt;
        }

        /// <summary>
        /// Runs multiple SQL mutations as one transaction on the helper's serialized connection.
        /// The callback may call this helper's Execute/Select methods; Monitor is re-entrant on
        /// the calling thread and they reuse the same connection until the transaction commits.
        /// </summary>
        public void RunInTransaction(Action<SQLiteConnection> action)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));
            using (var conn = GetConnection())
            {
                conn.RunInTransaction(() => action(conn));
            }
        }

        /// <summary>
        /// Executes a scalar query while preserving the helper's serialized connection access.
        /// This is primarily used by startup recovery to run SQLite integrity checks before the
        /// application starts reading cached entities.
        /// </summary>
        public T ExecuteScalar<T>(string sql, params object[] args)
        {
            using (var conn = GetConnection())
            {
                return conn.ExecuteScalar<T>(sql, args);
            }
        }

        public void ClearTable(List<Type> tables)
        {
            using (var conn = GetConnection())
            {
                foreach (Type t in tables)
                {
                    conn.DeleteAll(t);
                }
            }
        }

        /// <summary>
        /// Atomically replaces the contents of one or more tables. Clearing the old rows,
        /// inserting the replacement rows, and writing associated metadata must share one
        /// SQLite transaction so a process crash cannot leave a half-empty repository.
        /// </summary>
        public void ReplaceRecordsInTransaction(List<Type> tables, List<object> records)
        {
            using (var conn = GetConnection())
            {
                conn.RunInTransaction(() =>
                {
                    if (tables != null)
                    {
                        foreach (var table in tables)
                        {
                            if (table != null) conn.DeleteAll(table);
                        }
                    }
                    if (records != null)
                    {
                        foreach (var record in records)
                        {
                            if (record != null) conn.InsertOrReplace(record);
                        }
                    }
                });
            }
        }

        public int DeleteInTransaction(List<object> olist)
        {
            int n = 0;
            if (olist != null && olist.Count > 0)
            {
                using (var conn = GetConnection())
                {
                    conn.RunInTransaction(() =>
                    {
                        foreach (var et in olist)
                        {
                            n += conn.Delete(et);
                        }
                    });
                }
            }
            return n;
        }

        public List<T> ReadRecords<T>(Expression<Func<T, bool>> predicate = null) where T : new()
        {
            List<T> ets = new List<T>();
            using (var conn = GetConnection())
            {
                try
                {
                    var tableQuery = conn.Table<T>();
                    if (predicate != null)
                    {
                        tableQuery = tableQuery.Where(predicate);
                    }
                    ets.AddRange(tableQuery);
                }
                catch (Exception e)
                {
                    Log.Exception(e);
                }
            }
            return ets;
        }

        // Use for decisions where a partial result must not be accepted as complete.
        public List<T> SelectStrict<T>(string query, params object[] args) where T : new()
        {
            using (var conn = GetConnection())
            {
                return conn.QueryStrict<T>("select * from " + typeof(T).Name + " " + query, args);
            }
        }

        public List<object> Select(Type type, string query, params object[] args)
        {
            using (var conn = GetConnection())
            {
                var map = new TableMapping(type, CreateFlags.None);
                var sql = string.Format("select * from {0} ", type.Name);
                if (!string.IsNullOrEmpty(query))
                {
                    sql += query;
                }
                return conn.Query(map, sql, args);
            }
        }


        public List<T> Select<T>(string select) where T : new()
        {
            var ets = new List<T>();
            using (var conn = GetConnection())
            {
                try
                {
                    ets = conn.Query<T>(select, new object[0]);
                }
                catch (Exception e)
                {
                    Log.Exception(e);
                }
            }
            return ets;
        }

        public List<T> SelectLimitCount<T>(int count, string orderByField, bool descending) where T : new()
        {
            var sql = string.Format("select * from {0} order by {1} {2} limit 0,{3}", typeof(T).Name, orderByField, descending ? "desc" : "asc", count);
            return Select<T>(sql);
        }

        public List<object> ReadTable(Type type)
        {
            return ReadMultiRecordByPropertyValue(type, null, 0);
        }

        // Typed, fail-fast full-table read for hot repository paths. Unlike the
        // reflection-based Type overload, SQLiteConnection.Query<T> uses its
        // cached generic mapping and avoids a List<object> plus a second cast list.
        // Deliberately do not swallow SQLite errors: a partial/empty corpus must
        // never be published as a valid Knowledge V2 snapshot.
        public List<T> ReadTableStrict<T>() where T : new()
        {
            using (var conn = GetConnection())
            {
                var sql = string.Format("select * from {0}", typeof(T).Name);
                return conn.QueryStrict<T>(sql, new object[0]);
            }
        }

        public List<T> ReadTable<T>()
        {
            var ets = ReadTable(typeof(T));
            return ets == null ? null : ets.ConvertAll<T>(k => (T)k);
        }

        public static string GetSqlStr(object v)
        {
            if (v == null) return null;
            if (v is string) return "'" + v.ToString().Replace("'", "''") + "'";
            if (v is DateTime)
            {
                throw new Exception("用Long代替DateTime字段");
            }
            if (v is bool)
            {
                return ((bool)v) ? "1" : "0";
            }
            if (v.GetType().IsEnum)
            {
                return ((int)v).ToString();
            }
            return v.ToString();
        }

        public bool ContainsRecord<T>(Expression<Func<T, bool>> predicate) where T : new()
        {
            return ReadOneRecord<T>(predicate) != null;
        }

    }
}
