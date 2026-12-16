namespace Test.Shared
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Net;
    using System.Net.Http;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Extensions.Logging;
    using OpenAuditLog;
    using OpenAuditLog.Storage;

    /// <summary>
    /// Disposable wrapper that creates an AuditLog backed by a unique, temporary Sqlite
    /// database and cleans the file up on disposal.  Keeps each test isolated so they can
    /// run in parallel without contending on the same database.
    /// </summary>
    internal sealed class TempAuditLog : IDisposable
    {
        /// <summary>
        /// The audit log under test.
        /// </summary>
        internal AuditLog Log { get; }

        /// <summary>
        /// Database path.
        /// </summary>
        internal string Path { get; }

        /// <summary>
        /// Instantiate the wrapper.
        /// </summary>
        /// <param name="intervalMs">Emitter interval in milliseconds.  Kept small so integration tests do not wait on the 5000ms default.</param>
        /// <param name="configure">Optional additional configuration.</param>
        internal TempAuditLog(int intervalMs = 50, Action<AuditLogOptions> configure = null)
        {
            Path = TempDatabase.CreatePath();

            AuditLogOptions options = TestOptions.Fast(Path);
            options.IntervalMs = intervalMs;
            configure?.Invoke(options);

            Log = new AuditLog(options);
        }

        /// <summary>
        /// Dispose of the audit log and best-effort delete the backing database files.
        /// </summary>
        public void Dispose()
        {
            try { Log.Dispose(); }
            catch { /* best effort */ }

            TempDatabase.DeleteWithRetry(Path);
        }
    }

    /// <summary>
    /// Option presets for tests.
    /// </summary>
    internal static class TestOptions
    {
        /// <summary>
        /// Options with a fast emitter and short, deterministic retry backoff.
        /// </summary>
        internal static AuditLogOptions Fast(string path = null)
        {
            AuditLogOptions options = new AuditLogOptions
            {
                DatabaseFilename = path ?? TempDatabase.CreatePath(),
                IntervalMs = 50,
                ShutdownTimeoutMs = 10000
            };

            options.Retry.InitialDelayMs = 10;
            options.Retry.MaxDelayMs = 50;
            options.Retry.JitterRatio = 0;
            return options;
        }

        /// <summary>
        /// Options for manually driven tests: no background emitter, immediate retries, controllable clock.
        /// </summary>
        internal static AuditLogOptions Manual(TestClock clock = null)
        {
            AuditLogOptions options = Fast();
            options.StartEmitter = false;
            options.Retry.InitialDelayMs = 0;
            if (clock != null) options.UtcNow = () => clock.UtcNow;
            return options;
        }
    }

    /// <summary>
    /// A manually driven AuditLog over an in-memory store.
    /// </summary>
    internal sealed class ManualAuditLog : IDisposable
    {
        internal AuditLog Log { get; }

        internal InMemoryAuditLogStore Store { get; } = new InMemoryAuditLogStore();

        internal TestClock Clock { get; } = new TestClock();

        internal ManualAuditLog(Action<AuditLogOptions> configure = null)
        {
            AuditLogOptions options = TestOptions.Manual(Clock);
            configure?.Invoke(options);
            Log = new AuditLog(options, Store);
        }

        public void Dispose()
        {
            Log.Dispose();
        }
    }

    /// <summary>
    /// Controllable clock.
    /// </summary>
    internal sealed class TestClock
    {
        private long _Ticks = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

        internal DateTime UtcNow
        {
            get { return new DateTime(Interlocked.Read(ref _Ticks), DateTimeKind.Utc); }
        }

        internal void Advance(TimeSpan by)
        {
            Interlocked.Add(ref _Ticks, by.Ticks);
        }
    }

    /// <summary>
    /// Temp database path and cleanup helpers shared by Sqlite-backed tests.
    /// </summary>
    internal static class TempDatabase
    {
        /// <summary>
        /// Create a unique database path for a test.
        /// </summary>
        /// <returns>Database path.</returns>
        internal static string CreatePath()
        {
            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "oal-tests");
            Directory.CreateDirectory(dir);
            return System.IO.Path.Combine(dir, Guid.NewGuid().ToString() + ".db");
        }

        /// <summary>
        /// Best-effort delete of a database file and its WAL/SHM companions.
        /// </summary>
        /// <param name="path">Database path.</param>
        internal static void DeleteWithRetry(string path)
        {
            if (String.IsNullOrEmpty(path)) return;

            foreach (string file in new[] { path, path + "-wal", path + "-shm" })
            {
                for (int i = 0; i < 120; i++)
                {
                    try
                    {
                        if (File.Exists(file)) File.Delete(file);
                        break;
                    }
                    catch
                    {
                        Thread.Sleep(50);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Temporary directory deleted on dispose.
    /// </summary>
    internal sealed class TempDirectory : IDisposable
    {
        internal string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "oal-tests", "dir-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
            catch { /* best effort */ }
        }
    }

    /// <summary>
    /// Small polling helper for integration-style assertions against the asynchronous emitter.
    /// </summary>
    internal static class Wait
    {
        /// <summary>
        /// Poll a predicate until it returns true or the timeout elapses.
        /// Returns true if the condition was satisfied.
        /// </summary>
        /// <param name="condition">Condition to evaluate.</param>
        /// <param name="timeoutMs">Maximum time to wait, in milliseconds.</param>
        /// <param name="pollMs">Polling interval, in milliseconds.</param>
        /// <returns>True if the condition was satisfied before the timeout.</returns>
        internal static bool Until(Func<bool> condition, int timeoutMs = 20000, int pollMs = 25)
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (condition()) return true;
                Thread.Sleep(pollMs);
            }

            return condition();
        }
    }

    /// <summary>
    /// A captured HTTP request.
    /// </summary>
    internal sealed class CapturedRequest
    {
        internal HttpMethod Method { get; set; }

        internal Uri Uri { get; set; }

        internal string Body { get; set; }

        internal string ContentType { get; set; }

        internal Dictionary<string, string> Headers { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// HttpMessageHandler stub that records requests and returns a configurable response.
    /// </summary>
    internal sealed class StubHttpHandler : HttpMessageHandler
    {
        internal ConcurrentQueue<CapturedRequest> Requests { get; } = new ConcurrentQueue<CapturedRequest>();

        internal Func<CapturedRequest, HttpStatusCode> Responder { get; set; } = _ => HttpStatusCode.OK;

        internal string ResponseBody { get; set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CapturedRequest captured = new CapturedRequest
            {
                Method = request.Method,
                Uri = request.RequestUri,
                Body = request.Content != null ? await request.Content.ReadAsStringAsync().ConfigureAwait(false) : null,
                ContentType = request.Content?.Headers.ContentType?.MediaType
            };

            foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers)
                captured.Headers[header.Key] = String.Join(",", header.Value);
            if (request.Content != null)
            {
                foreach (KeyValuePair<string, IEnumerable<string>> header in request.Content.Headers)
                    captured.Headers[header.Key] = String.Join(",", header.Value);
            }

            Requests.Enqueue(captured);
            return new HttpResponseMessage(Responder(captured)) { Content = new StringContent(ResponseBody) };
        }
    }

    /// <summary>
    /// Minimal ILoggerFactory capturing messages.
    /// </summary>
    internal sealed class CapturingLoggerFactory : ILoggerFactory
    {
        internal ConcurrentQueue<KeyValuePair<LogLevel, string>> Messages { get; } = new ConcurrentQueue<KeyValuePair<LogLevel, string>>();

        internal ConcurrentQueue<string> Categories { get; } = new ConcurrentQueue<string>();

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public ILogger CreateLogger(string categoryName)
        {
            Categories.Enqueue(categoryName);
            return new CapturingLogger(this);
        }

        public void Dispose()
        {
        }

        private sealed class CapturingLogger : ILogger
        {
            private readonly CapturingLoggerFactory _Factory;

            internal CapturingLogger(CapturingLoggerFactory factory)
            {
                _Factory = factory;
            }

            public IDisposable BeginScope<TState>(TState state) where TState : notnull
            {
                return null;
            }

            public bool IsEnabled(LogLevel logLevel)
            {
                return true;
            }

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
            {
                _Factory.Messages.Enqueue(new KeyValuePair<LogLevel, string>(logLevel, formatter(state, exception)));
            }
        }
    }

    /// <summary>
    /// ILoggerFactory whose loggers always throw, as a broken logging provider would.
    /// </summary>
    internal sealed class ThrowingLoggerFactory : ILoggerFactory
    {
        public void AddProvider(ILoggerProvider provider)
        {
        }

        public ILogger CreateLogger(string categoryName)
        {
            return new ThrowingLogger();
        }

        public void Dispose()
        {
        }

        private sealed class ThrowingLogger : ILogger
        {
            public IDisposable BeginScope<TState>(TState state) where TState : notnull
            {
                return null;
            }

            public bool IsEnabled(LogLevel logLevel)
            {
                return true;
            }

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
            {
                throw new InvalidOperationException("logging provider failed");
            }
        }
    }
}
