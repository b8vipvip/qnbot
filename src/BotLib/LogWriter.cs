using BotLib.Misc;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BotLib
{
    public class LogWriter : IDisposable
    {
        public LogWriter(string fn, bool saveLogByDay, int maxByte)
        {
            _start = DateTime.Now;
            _file = new LoopSaveFile(fn, maxByte, saveLogByDay);
            WriteLine(string.Format("\r\n============  日志启动({0})  ============", DateTime.Now.ToString()));
        }

        public string FileName
        {
            get { return _file == null ? string.Empty : _file.FileName; }
        }

        public void Flush()
        {
            lock (_lifecycleSync)
            {
                if (_file != null) _file.Flush();
            }
        }

        public void WriteEnvironmentString(string env)
        {
            _environmentStr = env;
            WriteLine(string.Format("{0}：程序版本={1}\r\n-------------------------------------\r\n", DateTime.Now.ToString(), env));
        }

        public void Close(string reason)
        {
            lock (_lifecycleSync)
            {
                if (_isClosed) return;
                if (_file != null)
                {
                    _file.WriteLine(string.Format("日志关闭({1})：原因={3},持续时间={0},托管内存占用={4}MB\r\n程序版本={2}\r\n===============================\r\n", new object[]
                    {
                        (DateTime.Now - _start).TotalSeconds,
                        DateTime.Now.ToString(),
                        _environmentStr,
                        reason,
                        ((double)GC.GetTotalMemory(false) / Math.Pow(2.0, 20.0)).ToString("0.0")
                    }));
                }
                _isClosed = true;
                if (_file != null) _file.Close();
            }
        }

        public void Dispose()
        {
            Close("Dispose");
        }

        public void Clear()
        {
            lock (_lifecycleSync)
            {
                if (!_isClosed && _file != null) _file.Clear();
            }
        }

        public void Write(string text, string tag, bool writeStackTrace = false, string stackTrace = null)
        {
            lock (_lifecycleSync)
            {
                if (_isClosed || _file == null) return;
                bool limitSameStringWriteCount = LimitSameStringWriteCount;
                if (limitSameStringWriteCount)
                {
                    int cnt = UpdateWriteCount(text);
                    if (cnt > 0 && cnt < 20 && cnt % 10 == 0)
                    {
                        text = string.Concat(new object[]
                        {
                            "第",
                            cnt,
                            "次发生该写入,超出20次将不再提示",
                            Environment.NewLine,
                            text
                        });
                    }
                    if (cnt > 20) return;
                }
                text = string.Concat(tag,"(",DateTime.Now.ToString(),"):",text, Environment.NewLine);
                if (writeStackTrace)
                {
                    if (string.IsNullOrEmpty(stackTrace)) stackTrace = GetStackTrace(4);
                    text = text + stackTrace + Environment.NewLine;
                }
                _file.WriteLine(text);
            }
        }

        public static string GetStackTrace(int skipFrames = 1)
        {
            var stackTrace = new StackTrace(skipFrames);
            var builder = new StringBuilder();
            foreach (var stackFrame in stackTrace.GetFrames() ?? new StackFrame[0])
            {
                var method = stackFrame.GetMethod();
                if (method == null) continue;
                var type = method.ReflectedType ?? method.DeclaringType;
                string fullName = type == null ? "<unknown>" : type.FullName;
                builder.AppendLine(string.Format("{0}:   {1}", fullName, method.ToString()));
            }
            return builder.ToString();
        }

        public void Error(string text)
        {
            Write(text, "ERROR");
        }

        public void Info(string text)
        {
            Write(text, "Info");
        }

        public void Debug(string text)
        {
            Write(text, "Debug");
        }

        public void Exception(string msg)
        {
            Write(msg, "Exception");
        }

        private int UpdateWriteCount(string text)
        {
            // Field logs can carry a different session ID on every reconnect.
            // A lifetime dictionary of whole log strings retains those IDs
            // indefinitely, even though the underlying log segments rotate.
            text = text ?? string.Empty;
            if (text.Length > 8192) return 0; // Do not retain oversized payloads.
            lock (_writeCountSync)
            {
                int count;
                if (_wcache.TryGetValue(text, out count))
                {
                    if (count < 21) count++;
                    _wcache[text] = count;
                    return count;
                }

                while (_wcache.Count >= MaxWriteCountKeys && _writeCountOrder.Count > 0)
                {
                    _wcache.Remove(_writeCountOrder.Dequeue());
                }
                _wcache[text] = 0;
                _writeCountOrder.Enqueue(text);
                return 0;
            }
        }

        public void Assert(string msg)
        {
            Write(msg, "Assert", false, null);
        }

        public void Show()
        {
            try
            {
                if (File.Exists(_file.FileName))
                {
                    Process.Start(_file.FileName);
                }
            }
            catch
            {
            }
        }

        public void TimeElapse(string title, DateTime t0)
        {
            Info(title + ",ms=" + (DateTime.Now - t0).TotalMilliseconds);
        }

        public void WriteLine(string msg)
        {
            lock (_lifecycleSync)
            {
                if (!_isClosed && _file != null) _file.WriteLine(msg);
            }
        }

        public void StackTrace()
        {
            Write("", "StackTrace", true, null);
        }

        public void CopyTo(string dest)
        {
            Close("复制日志");
            if (File.Exists(dest))
            {
                File.Delete(dest);
            }
            File.Copy(_file.FileName, dest);
        }

        private readonly object _lifecycleSync = new object();
        private bool _isClosed;
        private LoopSaveFile _file;

        private string _environmentStr = "未命名版本";

        private DateTime _start;

        public bool LimitSameStringWriteCount = true;

        private const int MaxWriteCountKeys = 2048;
        private readonly object _writeCountSync = new object();
        private readonly Queue<string> _writeCountOrder = new Queue<string>();
        private readonly Dictionary<string, int> _wcache = new Dictionary<string, int>(StringComparer.Ordinal);

        private class LoopSaveFile
        {
            private const string SegmentTimestampFormat = "yyyyMMdd-HHmmss-fff";
            private const int SegmentTimestampLength = 19;
            private const int MaxSegmentSequenceExclusive = 10000;
            private const int DefaultSegmentBytes = 1024 * 1024;
            private const int OversizedEntryChunkChars = 400 * 1024;
            private static readonly TimeSpan LogRetention = TimeSpan.FromHours(24);
            private static readonly TimeSpan MaintenanceInterval = TimeSpan.FromMinutes(1);

            public string FileName { get; set; }
            private bool _saveLogByDay;
            private NoReEnterTimer _timer;
            private readonly object _writeSync = new object();
            private int _closed;
            private int _limitFileSize;
            private DateTime _lastMaintenanceUtc = DateTime.MinValue;
            private ConcurrentQueue<string> _cache = new ConcurrentQueue<string>();
            private IEnumerator<string> _entryParts;
            private string _nextPart;
            private readonly Encoding _encoding = Encoding.GetEncoding("gb2312");

            public LoopSaveFile(string fn, int maxFileByte, bool saveLogByDay)
            {
                FileName = fn;
                // Runtime log files are strict 1024 KiB segments. A normal process restart keeps
                // appending to the same active file; only size rollover may archive it here.
                _limitFileSize = maxFileByte > 0
                    ? Math.Min(maxFileByte, DefaultSegmentBytes)
                    : DefaultSegmentBytes;
                _saveLogByDay = saveLogByDay;
                EnsureDirectory();
                MaintainLogFiles(true);
                _timer = new NoReEnterTimer(WriteLoop, 1000, 0);
            }

            ~LoopSaveFile()
            {
                Close();
            }

            private void EnsureDirectory()
            {
                try
                {
                    var directory = Path.GetDirectoryName(FileName);
                    if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
                }
                catch
                {
                }
            }

            private void WriteLoop()
            {
                lock (_writeSync) WriteLoopCore();
            }

            private void WriteLoopCore()
            {
                StreamWriter writer = null;
                try
                {
                    MaintainLogFiles(false);
                    if (_nextPart == null && _entryParts == null && _cache.IsEmpty) return;

                    var currentBytes = CurrentFileLength();
                    string part;
                    while (TryPeekNextPart(out part))
                    {
                        var entryBytes = _encoding.GetByteCount(part + Environment.NewLine);
                        if (currentBytes > 0 && currentBytes + entryBytes > _limitFileSize)
                        {
                            CloseSegmentWriter(ref writer);
                            // The active file is still full if the rename failed.
                            // Leave this part at the head of the buffer for a retry.
                            if (!TryRotateCurrentFile()) return;
                            currentBytes = 0;
                        }

                        // A failed open has not attempted this record. Leave the peeked part for retry.
                        if (writer == null) writer = OpenStream(true);
                        // After a write begins, its outcome can be ambiguous; do not replay this part.
                        _nextPart = null;
                        writer.WriteLine(part);
                        currentBytes += entryBytes;

                        if (currentBytes >= _limitFileSize)
                        {
                            CloseSegmentWriter(ref writer);
                            if (!TryRotateCurrentFile()) return;
                            currentBytes = 0;
                        }
                    }

                }
                catch
                {
                    // Logging must never crash the Bot.
                }
                finally
                {
                    try { CloseSegmentWriter(ref writer); }
                    catch { /* A partial write or flush may already have reached disk. */ }
                }
            }

            private bool TryPeekNextPart(out string part)
            {
                while (_nextPart == null)
                {
                    if (_entryParts == null)
                    {
                        string value;
                        if (!_cache.TryDequeue(out value)) break;
                        _entryParts = SplitOversizedEntry(value ?? string.Empty).GetEnumerator();
                    }
                    if (_entryParts.MoveNext()) _nextPart = _entryParts.Current;
                    else
                    {
                        _entryParts.Dispose();
                        _entryParts = null;
                    }
                }
                part = _nextPart;
                return part != null;
            }

            private IEnumerable<string> SplitOversizedEntry(string value)
            {
                if (_encoding.GetByteCount(value + Environment.NewLine) <= _limitFileSize)
                {
                    yield return value;
                    yield break;
                }

                var offset = 0;
                while (offset < value.Length)
                {
                    var take = Math.Min(OversizedEntryChunkChars, value.Length - offset);
                    var chunk = value.Substring(offset, take);
                    while (take > 256 && _encoding.GetByteCount(chunk + Environment.NewLine) > _limitFileSize)
                    {
                        take /= 2;
                        chunk = value.Substring(offset, take);
                    }
                    yield return chunk;
                    offset += take;
                }
            }

            private static void CloseSegmentWriter(ref StreamWriter writer)
            {
                var owned = writer;
                writer = null;
                if (owned != null) owned.Dispose();
            }

            public string GetFileNameFromDate(DateTime date)
            {
                FileInfo fileInfo = new FileInfo(FileName);
                int length = FileName.LastIndexOf(fileInfo.Extension);
                return FileName.Substring(0, length) + date.ToString("yyyy-MM-dd") + fileInfo.Extension;
            }

            private StreamWriter OpenStream(bool append)
            {
                EnsureDirectory();
                FileStream stream = new FileStream(FileName, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
                return new StreamWriter(stream, _encoding);
            }

            private long CurrentFileLength()
            {
                try
                {
                    return File.Exists(FileName) ? new FileInfo(FileName).Length : 0L;
                }
                catch
                {
                    return 0L;
                }
            }

            private void MaintainLogFiles(bool force)
            {
                var nowUtc = DateTime.UtcNow;
                if (!force && nowUtc - _lastMaintenanceUtc < MaintenanceInterval) return;
                _lastMaintenanceUtc = nowUtc;

                try
                {
                    if (File.Exists(FileName))
                    {
                        var current = new FileInfo(FileName);
                        if (current.Length >= _limitFileSize)
                        {
                            TryRotateCurrentFile();
                        }
                    }
                }
                catch
                {
                }

                // Retention only deletes archived segments. It must never roll the active file
                // merely because that file is older than 24 hours.
                DeleteExpiredSegments(nowUtc.Subtract(LogRetention));
            }

            private string BuildSegmentFileName(DateTime stampUtc, int sequence)
            {
                var directory = Path.GetDirectoryName(FileName) ?? string.Empty;
                var stem = Path.GetFileNameWithoutExtension(FileName);
                var extension = Path.GetExtension(FileName);
                var name = stem + "." + stampUtc.ToLocalTime().ToString(SegmentTimestampFormat, CultureInfo.InvariantCulture)
                    + "." + sequence.ToString("D3", CultureInfo.InvariantCulture) + extension;
                return Path.Combine(directory, name);
            }

            private bool TryRotateCurrentFile()
            {
                try
                {
                    if (!File.Exists(FileName)) return true;
                    var info = new FileInfo(FileName);
                    if (info.Length <= 0) return true;

                    var stamp = info.LastWriteTimeUtc == DateTime.MinValue ? DateTime.UtcNow : info.LastWriteTimeUtc;
                    for (var sequence = 0; sequence < MaxSegmentSequenceExclusive; sequence++)
                    {
                        var destination = BuildSegmentFileName(stamp, sequence);
                        if (File.Exists(destination) || Directory.Exists(destination)) continue;
                        File.Move(FileName, destination);
                        return true;
                    }
                }
                catch
                {
                }
                return false;
            }

            private static bool IsRotatedSegment(string path, string prefix, string extension)
            {
                var fileName = Path.GetFileName(path);
                if (!fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    || !fileName.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) return false;

                var payloadLength = fileName.Length - prefix.Length - extension.Length;
                if (payloadLength != SegmentTimestampLength + 4
                    && payloadLength != SegmentTimestampLength + 5) return false;
                if (fileName[prefix.Length + SegmentTimestampLength] != '.') return false;

                DateTime stamp;
                if (!DateTime.TryParseExact(fileName.Substring(prefix.Length, SegmentTimestampLength),
                    SegmentTimestampFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out stamp)) return false;

                var sequenceText = fileName.Substring(prefix.Length + SegmentTimestampLength + 1,
                    payloadLength - SegmentTimestampLength - 1);
                int sequence;
                return int.TryParse(sequenceText, NumberStyles.None, CultureInfo.InvariantCulture, out sequence)
                    && sequence >= 0 && sequence < MaxSegmentSequenceExclusive
                    && string.Equals(sequenceText, sequence.ToString("D3", CultureInfo.InvariantCulture), StringComparison.Ordinal);
            }

            private void DeleteExpiredSegments(DateTime cutoffUtc)
            {
                try
                {
                    var directory = Path.GetDirectoryName(FileName);
                    if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return;
                    var stem = Path.GetFileNameWithoutExtension(FileName);
                    var extension = Path.GetExtension(FileName);
                    var prefix = stem + ".";
                    var pattern = prefix + "*" + extension;
                    foreach (var path in Directory.GetFiles(directory, pattern))
                    {
                        try
                        {
                            if (string.Equals(path, FileName, StringComparison.OrdinalIgnoreCase)) continue;
                            if (!IsRotatedSegment(path, prefix, extension)) continue;
                            var info = new FileInfo(path);
                            if (info.LastWriteTimeUtc < cutoffUtc) info.Delete();
                        }
                        catch
                        {
                        }
                    }
                }
                catch
                {
                }
            }

            public void Clear()
            {
                lock (_writeSync)
                {
                    if (_closed != 0) return;
                    try
                    {
                        using (OpenStream(false))
                        {
                        }
                        // Discard pre-clear buffered entries only after truncation succeeds.
                        _nextPart = null;
                        if (_entryParts != null)
                        {
                            _entryParts.Dispose();
                            _entryParts = null;
                        }
                        string ignored;
                        while (_cache.TryDequeue(out ignored)) { }
                    }
                    catch
                    {
                    }
                }
            }

            public void WriteLine(string text)
            {
                lock (_writeSync)
                {
                    if (_closed != 0) return;
                    _cache.Enqueue(text);
                }
            }

            public void Flush()
            {
                WriteLoop();
            }

            public void Close()
            {
                NoReEnterTimer timer;
                lock (_writeSync)
                {
                    if (Interlocked.Exchange(ref _closed, 1) != 0) return;
                    timer = _timer;
                    _timer = null;
                }

                // Stop the per-file background thread before the final serialized flush.
                // The write lock prevents the timer callback and Close from opening the
                // same active file concurrently.
                if (timer != null) timer.Stop();
                lock (_writeSync) WriteLoopCore();
            }
        }
    }
}