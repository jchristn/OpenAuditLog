namespace Test.Shared
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Diagnostics.Metrics;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Net.Sockets;
    using System.Text;
    using System.Text.Json;
    using System.Text.Json.Nodes;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Extensions.Configuration;
    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.Extensions.Logging;
    using OpenAuditLog;
    using OpenAuditLog.Formatting;
    using OpenAuditLog.Storage;
    using OpenAuditLog.Targets;
    using OpenAuditLog.Telemetry;
    using Touchstone.Core;

    /// <summary>
    /// Feature suites: formatters, built-in targets, telemetry, logging and dependency injection.
    /// </summary>
    public static partial class OpenAuditLogSuites
    {
        #region Formatters

        private static AuditLogEntry SampleEntry()
        {
            return new AuditLogEntry
            {
                GUID = "e-1",
                Type = "Login|Attempt",
                Result = EventResult.Denied,
                Identity = "alice",
                Source = "10.0.0.1",
                Target = new { Host = "db" },
                Resource = "orders",
                Metadata = new { Note = "a=b\nc" },
                ContentLength = 42,
                CreatedUtc = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                Sequence = 3,
                Hash = "abc",
                PreviousHash = "def"
            };
        }

        private static TestSuiteDescriptor FormatterSuite()
        {
            string suiteId = "formatters";
            return new TestSuiteDescriptor(
                suiteId,
                "CEF and OCSF formatters",
                new List<TestCaseDescriptor>
                {
                    new TestCaseDescriptor(suiteId, "cef_header_and_escaping", "CEF output has a valid header and escapes reserved characters", _ =>
                    {
                        string cef = AuditLogFormatters.ToCef(SampleEntry(), "Acme", "Portal", "9.9");
                        Assert(cef.StartsWith("CEF:0|Acme|Portal|9.9|Login\\|Attempt|Login\\|Attempt Denied|7|"), "Header: " + cef);
                        Assert(cef.Contains("rt=1893456000000") && cef.Contains("externalId=e-1") && cef.Contains("suser=alice"), "Core extensions: " + cef);
                        Assert(cef.Contains("cs4={\"Note\":\"a\\=b\\\\nc\"}"), "Extension escaping of '=' and '\\': " + cef);
                        string lines = AuditLogFormatters.ToCef(new AuditLogEntry { Metadata = "line1\r\nline2\nline3" });
                        Assert(lines.Contains("cs4=line1\\nline2\\nline3") && !lines.Contains("\n"), "Literal newlines become \\n: " + lines);
                        Assert(cef.Contains("cs1=10.0.0.1") && cef.Contains("cs2={\"Host\":\"db\"}") && cef.Contains("cs3=orders"), "Object extensions: " + cef);
                        Assert(cef.Contains("fsize=42") && cef.Contains("cn1=3") && cef.Contains("cs5=abc") && cef.Contains("cs6=def"), "Optional extensions: " + cef);
                        Assert(!cef.Contains("\n"), "CEF must be a single line.");
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "cef_minimal_and_severity", "CEF handles minimal entries and maps severity by result", _ =>
                    {
                        string cef = AuditLogFormatters.ToCef(new AuditLogEntry { Result = EventResult.Success });
                        Assert(cef.StartsWith("CEF:0|OpenAuditLog|OpenAuditLog|") && cef.Contains("|event|event Success|3|"), "Minimal: " + cef);
                        Assert(!cef.Contains("suser=") && !cef.Contains("cs1="), "Absent fields omitted.");
                        Assert(AuditLogFormatters.ToCef(new AuditLogEntry { Result = EventResult.Failure }).Contains("|5|"), "Failure severity.");
                        AssertThrows<ArgumentNullException>(() => AuditLogFormatters.ToCef(null), "Null entry.");
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "cef_with_delivered_json_values", "CEF renders JSON DOM values from delivered entries", _ =>
                    {
                        AuditLogEntry delivered = new AuditLogModel(SampleEntry()).ToAuditLogEntry();
                        string cef = AuditLogFormatters.ToCef(delivered);
                        Assert(cef.Contains("suser=alice") && cef.Contains("cs2={\"Host\":\"db\"}"), "JsonElement rendering: " + cef);
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "ocsf_mapping", "OCSF mapping sets class, status, actor and unmapped fields", _ =>
                    {
                        JsonObject o = AuditLogFormatters.ToOcsf(SampleEntry());
                        Assert((int)o["class_uid"] == 6003 && (int)o["category_uid"] == 6 && (int)o["type_uid"] == 600399, "Class fields.");
                        Assert((int)o["status_id"] == 2 && (string)o["status"] == "Failure" && (string)o["status_detail"] == "Denied" && (int)o["severity_id"] == 3, "Status fields.");
                        Assert((long)o["time"] == 1893456000000 && (string)o["activity_name"] == "Login|Attempt", "Time and activity.");
                        Assert((string)o["actor"]["user"]["name"] == "alice" && (string)o["src_endpoint"]["name"] == "10.0.0.1", "Actor and source.");
                        Assert((string)o["metadata"]["uid"] == "e-1" && (long)o["metadata"]["sequence"] == 3 && (string)o["metadata"]["version"] == AuditLogFormatters.OcsfVersion, "Metadata.");
                        Assert((string)o["unmapped"]["target"]["Host"] == "db" && (long)o["unmapped"]["content_length"] == 42 && (string)o["unmapped"]["hash"] == "abc", "Unmapped.");

                        JsonObject ok = AuditLogFormatters.ToOcsf(new AuditLogEntry { Result = EventResult.Success });
                        Assert((int)ok["status_id"] == 1 && (int)ok["severity_id"] == 1 && ok["unmapped"] == null && ok["actor"] == null, "Success mapping.");
                        Assert((int)AuditLogFormatters.ToOcsf(new AuditLogEntry())["status_id"] == 0, "Unknown mapping.");
                        Assert(JsonNode.Parse(AuditLogFormatters.ToOcsfJson(new AuditLogModel(SampleEntry()).ToAuditLogEntry())) != null, "JSON from delivered entry parses.");
                        AssertThrows<ArgumentNullException>(() => AuditLogFormatters.ToOcsf(null), "Null entry.");
                        return Task.CompletedTask;
                    })
                });
        }

        #endregion

        #region Targets

        private static TestSuiteDescriptor TargetsSuite()
        {
            string suiteId = "builtin-targets";
            return new TestSuiteDescriptor(
                suiteId,
                "Built-in targets: webhook, Splunk HEC, Elasticsearch, JSON file and syslog",
                new List<TestCaseDescriptor>
                {
                    new TestCaseDescriptor(suiteId, "webhook_posts_json", "WebhookTarget POSTs the entry as JSON with custom headers", async token =>
                    {
                        StubHttpHandler stub = new StubHttpHandler();
                        using (WebhookTarget t = new WebhookTarget("hook", new Uri("https://example.test/audit"), new HttpClient(stub), "hook-guid"))
                        {
                            t.Headers["X-Api-Key"] = "k1";
                            Assert(t.GUID == "hook-guid" && t.Url.Host == "example.test", "Properties.");
                            Assert(await t.DeliverAsync(new AuditLogEntry { Type = "Hooked" }, token).ConfigureAwait(false), "2xx is success.");

                            CapturedRequest req = stub.Requests.Single();
                            Assert(req.Method == HttpMethod.Post && req.Uri.AbsolutePath == "/audit" && req.ContentType == "application/json", "Request line.");
                            Assert(req.Headers["X-Api-Key"] == "k1", "Custom header.");
                            Assert(Common.DeserializeJson<AuditLogEntry>(req.Body).Type == "Hooked", "Body.");

                            t.Method = HttpMethod.Put;
                            t.Serializer = e => "{\"custom\":true}";
                            await t.DeliverAsync(new AuditLogEntry(), token).ConfigureAwait(false);
                            Assert(stub.Requests.Last().Method == HttpMethod.Put && stub.Requests.Last().Body == "{\"custom\":true}", "Custom method and serializer.");
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "webhook_failure_includes_status", "A non-2xx response is a failure whose message includes the status and body", async token =>
                    {
                        StubHttpHandler stub = new StubHttpHandler { Responder = _ => HttpStatusCode.ServiceUnavailable, ResponseBody = "try later" };
                        using (WebhookTarget t = new WebhookTarget("hook", new Uri("https://example.test/"), new HttpClient(stub)))
                        {
                            HttpRequestException ex = null;
                            try { await t.DeliverAsync(new AuditLogEntry(), token).ConfigureAwait(false); } catch (HttpRequestException e) { ex = e; }
                            Assert(ex != null && ex.Message.Contains("503") && ex.Message.Contains("try later"), "Failure message: " + ex?.Message);
                        }
                        AssertThrows<ArgumentNullException>(() => new WebhookTarget("x", null), "Null URL.");
                    }),
                    new TestCaseDescriptor(suiteId, "webhook_end_to_end_with_retry", "An AuditLog delivers through a webhook and retries after a server error", async token =>
                    {
                        int calls = 0;
                        StubHttpHandler stub = new StubHttpHandler { Responder = _ => Interlocked.Increment(ref calls) == 1 ? HttpStatusCode.InternalServerError : HttpStatusCode.Accepted };
                        using (ManualAuditLog m = new ManualAuditLog())
                        using (WebhookTarget hook = new WebhookTarget("hook", new Uri("https://example.test/"), new HttpClient(stub)))
                        {
                            string lastError = null;
                            m.Log.EntrySendFailure += (s, a) => lastError = a.Exception?.Message;
                            m.Log.AddTarget(hook);
                            m.Log.AddEvent(new AuditLogEntry { Type = "E2E" });
                            await m.Log.FlushAsync(token).ConfigureAwait(false);
                            Assert(calls == 2 && m.Log.GetPendingCount() == 0, "Should succeed on the second attempt.");
                            Assert(lastError != null && lastError.Contains("500"), "First failure should be reported.");
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "webhook_owns_default_client", "A target without a supplied client creates and disposes its own", _ =>
                    {
                        WebhookTarget t = new WebhookTarget("hook", new Uri("https://example.test/"));
                        t.Dispose();
                        t.Dispose();
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "splunk_hec_payload", "SplunkHecTarget sends the HEC envelope with the Splunk authorization scheme", async token =>
                    {
                        StubHttpHandler stub = new StubHttpHandler();
                        using (SplunkHecTarget t = new SplunkHecTarget("splunk", new Uri("https://splunk.test:8088/services/collector/event"), "tok-123", new HttpClient(stub)))
                        {
                            t.Index = "audit";
                            t.Host = "web01";
                            await t.DeliverAsync(SampleEntry(), token).ConfigureAwait(false);

                            CapturedRequest req = stub.Requests.Single();
                            Assert(req.Headers["Authorization"] == "Splunk tok-123", "Authorization header.");
                            JsonNode body = JsonNode.Parse(req.Body);
                            Assert((double)body["time"] == 1893456000.0 && (string)body["index"] == "audit" && (string)body["host"] == "web01", "Envelope fields.");
                            Assert((string)body["sourcetype"] == "openauditlog" && (string)body["source"] == "OpenAuditLog", "Source fields.");
                            Assert((string)body["event"]["GUID"] == "e-1" && (string)body["event"]["Result"] == "Denied", "Event body.");

                            t.Index = null;
                            t.Host = null;
                            JsonNode bare = JsonNode.Parse(t.BuildPayload(new AuditLogEntry()));
                            Assert(bare["index"] == null && bare["host"] == null, "Optional fields omitted.");
                        }

                        StubHttpHandler failing = new StubHttpHandler { Responder = _ => HttpStatusCode.Forbidden };
                        using (SplunkHecTarget t = new SplunkHecTarget("splunk", new Uri("https://splunk.test/"), "tok", new HttpClient(failing)))
                        {
                            bool threw = false;
                            try { await t.DeliverAsync(new AuditLogEntry(), token).ConfigureAwait(false); } catch (HttpRequestException) { threw = true; }
                            Assert(threw, "403 should fail.");
                        }

                        AssertThrows<ArgumentNullException>(() => new SplunkHecTarget("s", null, "t"), "Null endpoint.");
                        AssertThrows<ArgumentNullException>(() => new SplunkHecTarget("s", new Uri("https://x/"), ""), "Empty token.");
                        AssertThrows<ArgumentNullException>(() => new SplunkHecTarget("s", new Uri("https://x/"), "t").BuildPayload(null), "Null entry.");
                    }),
                    new TestCaseDescriptor(suiteId, "elasticsearch_create_is_idempotent", "ElasticsearchTarget uses _create with the event GUID and treats 409 as success", async token =>
                    {
                        StubHttpHandler stub = new StubHttpHandler { Responder = r => r.Uri.AbsolutePath.EndsWith("/dup") ? HttpStatusCode.Conflict : HttpStatusCode.Created };
                        using (ElasticsearchTarget t = new ElasticsearchTarget("es", new Uri("https://es.test:9200/prefix"), "audit-logs", new HttpClient(stub)))
                        {
                            t.ApiKey = "key==";
                            Assert(await t.DeliverAsync(new AuditLogEntry { GUID = "abc" }, token).ConfigureAwait(false), "201 is success.");
                            Assert(await t.DeliverAsync(new AuditLogEntry { GUID = "dup" }, token).ConfigureAwait(false), "409 is success.");

                            CapturedRequest req = stub.Requests.First();
                            Assert(req.Method == HttpMethod.Put && req.Uri.AbsolutePath == "/prefix/audit-logs/_create/abc", "URI: " + req.Uri);
                            Assert(req.Headers["Authorization"] == "ApiKey key==", "API key header.");
                            Assert(JsonNode.Parse(req.Body)["@timestamp"] != null, "Document has @timestamp.");

                            t.ApiKey = null;
                            t.Username = "elastic";
                            t.Password = "pw";
                            await t.DeliverAsync(new AuditLogEntry(), token).ConfigureAwait(false);
                            Assert(stub.Requests.Last().Headers["Authorization"] == "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("elastic:pw")), "Basic auth header.");
                        }

                        StubHttpHandler failing = new StubHttpHandler { Responder = _ => HttpStatusCode.BadRequest };
                        using (ElasticsearchTarget t = new ElasticsearchTarget("es", new Uri("https://es.test/"), "i", new HttpClient(failing)))
                        {
                            bool threw = false;
                            try { await t.DeliverAsync(new AuditLogEntry(), token).ConfigureAwait(false); } catch (HttpRequestException) { threw = true; }
                            Assert(threw, "400 should fail.");
                            Assert(t.BaseUrl.AbsoluteUri == "https://es.test/" && t.IndexName == "i", "Properties.");
                        }

                        AssertThrows<ArgumentNullException>(() => new ElasticsearchTarget("es", null, "i"), "Null URL.");
                        AssertThrows<ArgumentNullException>(() => new ElasticsearchTarget("es", new Uri("https://x/"), ""), "Empty index.");
                        AssertThrows<ArgumentNullException>(() => ElasticsearchTarget.BuildDocument(null), "Null entry.");
                    }),
                    new TestCaseDescriptor(suiteId, "json_file_appends_lines", "JsonFileTarget appends one JSON object per line", async token =>
                    {
                        using (TempDirectory dir = new TempDirectory())
                        {
                            JsonFileTarget t = new JsonFileTarget("file", dir.Path, "events");
                            await t.DeliverAsync(new AuditLogEntry { Type = "One" }, token).ConfigureAwait(false);
                            await t.DeliverAsync(new AuditLogEntry { Type = "Two" }, token).ConfigureAwait(false);
                            t.Serializer = e => "{\"multi\":\n\"line\"}";
                            await t.DeliverAsync(new AuditLogEntry(), token).ConfigureAwait(false);

                            string[] lines = File.ReadAllLines(t.ActiveFile);
                            Assert(lines.Length == 3, "Three lines expected.");
                            Assert(Common.DeserializeJson<AuditLogEntry>(lines[0]).Type == "One" && Common.DeserializeJson<AuditLogEntry>(lines[1]).Type == "Two", "JSON lines.");
                            Assert(JsonNode.Parse(lines[2]) != null, "Newlines in serializer output are flattened.");
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "json_file_rotates", "JsonFileTarget rotates at the size limit and keeps only MaxFiles rotated files", async token =>
                    {
                        using (TempDirectory dir = new TempDirectory())
                        {
                            JsonFileTarget t = new JsonFileTarget("file", dir.Path) { MaxFileBytes = 200, MaxFiles = 2 };
                            for (int i = 0; i < 12; i++)
                            {
                                await t.DeliverAsync(new AuditLogEntry { Type = "Event" + i }, token).ConfigureAwait(false);
                            }

                            string[] rotated = Directory.GetFiles(dir.Path, "audit.*.jsonl").Where(f => !f.EndsWith("audit.jsonl")).ToArray();
                            Assert(rotated.Length == 2, "Exactly two rotated files should be kept, saw " + rotated.Length + ".");
                            Assert(File.Exists(t.ActiveFile) && new FileInfo(t.ActiveFile).Length <= 400, "Active file should exist and be small.");
                            Assert(File.ReadAllText(t.ActiveFile).Contains("Event11"), "Newest event is in the active file.");
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "json_file_validation", "JsonFileTarget validates its arguments", async token =>
                    {
                        AssertThrows<ArgumentNullException>(() => new JsonFileTarget("f", ""), "Empty directory.");
                        AssertThrows<ArgumentNullException>(() => new JsonFileTarget("f", "/tmp", ""), "Empty prefix.");
                        AssertThrows<ArgumentException>(() => new JsonFileTarget("f", "/tmp", "a/b"), "Invalid prefix.");
                        JsonFileTarget t = new JsonFileTarget("f", Path.GetTempPath());
                        AssertThrows<ArgumentOutOfRangeException>(() => t.MaxFileBytes = 0, "MaxFileBytes.");
                        AssertThrows<ArgumentOutOfRangeException>(() => t.MaxFiles = -1, "MaxFiles.");
                        t.Serializer = e => null;
                        bool threw = false;
                        try { await t.DeliverAsync(new AuditLogEntry(), token).ConfigureAwait(false); } catch (InvalidOperationException) { threw = true; }
                        Assert(threw, "Null serializer output should fail.");
                    }),
                    new TestCaseDescriptor(suiteId, "syslog_udp_rfc5424", "SyslogTarget sends RFC 5424 messages over UDP with a CEF body", async token =>
                    {
                        using (UdpClient listener = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
                        using (SyslogTarget t = new SyslogTarget("syslog", "127.0.0.1", ((IPEndPoint)listener.Client.LocalEndPoint).Port))
                        {
                            t.LocalHostname = "web 01";
                            Task<UdpReceiveResult> receive = listener.ReceiveAsync();
                            Assert(await t.DeliverAsync(SampleEntry(), token).ConfigureAwait(false), "UDP send succeeds.");
                            Assert(await Task.WhenAny(receive, Task.Delay(5000, token)).ConfigureAwait(false) == receive, "Datagram should arrive.");

                            string msg = Encoding.UTF8.GetString((await receive.ConfigureAwait(false)).Buffer);
                            Assert(msg.StartsWith("<108>1 2030-01-01T00:00:00.000000Z web01 OpenAuditLog - Login|Attempt - CEF:0|"), "Message: " + msg);
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "syslog_tcp_octet_counting", "SyslogTarget frames TCP messages with octet counting and reconnects after errors", async token =>
                    {
                        TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
                        listener.Start();
                        try
                        {
                            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                            using (SyslogTarget t = new SyslogTarget("syslog", "127.0.0.1", port, SyslogTransport.Tcp) { Formatter = e => "hello " + e.Type, Facility = 1, AppName = null })
                            {
                                Task<TcpClient> accept = listener.AcceptTcpClientAsync();
                                Assert(await t.DeliverAsync(new AuditLogEntry { Type = "A", Result = EventResult.Success }, token).ConfigureAwait(false), "First send.");
                                Assert(await t.DeliverAsync(new AuditLogEntry { Type = "B" }, token).ConfigureAwait(false), "Second send on the same connection.");

                                using (TcpClient server = await accept.ConfigureAwait(false))
                                {
                                    string frames = await ReadAtLeastAsync(server.GetStream(), 2, token).ConfigureAwait(false);
                                    string first = t.BuildMessage(new AuditLogEntry { Type = "A", Result = EventResult.Success, CreatedUtc = DateTime.UtcNow });
                                    Assert(first.StartsWith("<14>1 ") && first.Contains(" - A - hello A"), "Message: " + first);
                                    Assert(frames.Contains(" - A - hello A") && frames.Contains(" - B - hello B"), "Frames: " + frames);
                                    int space = frames.IndexOf(' ');
                                    int length = Int32.Parse(frames.Substring(0, space));
                                    Assert(frames.Substring(space + 1, length).EndsWith("hello A"), "Octet count should frame the first message exactly.");
                                }

                                listener.Stop();
                                bool failed = false;
                                for (int i = 0; i < 5 && !failed; i++)
                                {
                                    try { await t.DeliverAsync(new AuditLogEntry { Type = "C" }, token).ConfigureAwait(false); await Task.Delay(100, token).ConfigureAwait(false); }
                                    catch (Exception) { failed = true; }
                                }
                                Assert(failed, "Sending to a closed listener should eventually fail.");
                            }
                        }
                        finally
                        {
                            listener.Stop();
                        }
                    }),
                    new TestCaseDescriptor(suiteId, "syslog_validation", "SyslogTarget validates arguments and refuses use after dispose", async token =>
                    {
                        AssertThrows<ArgumentNullException>(() => new SyslogTarget("s", ""), "Empty host.");
                        AssertThrows<ArgumentOutOfRangeException>(() => new SyslogTarget("s", "h", 0), "Port 0.");
                        AssertThrows<ArgumentOutOfRangeException>(() => new SyslogTarget("s", "h", 70000), "Port too large.");
                        SyslogTarget t = new SyslogTarget("s", "h");
                        Assert(t.Port == 514 && t.Transport == SyslogTransport.Udp && t.Facility == 13, "Defaults.");
                        AssertThrows<ArgumentOutOfRangeException>(() => t.Facility = 24, "Facility.");
                        AssertThrows<ArgumentNullException>(() => t.BuildMessage(null), "Null entry.");
                        t.Dispose();
                        bool threw = false;
                        try { await t.DeliverAsync(new AuditLogEntry(), token).ConfigureAwait(false); } catch (ObjectDisposedException) { threw = true; }
                        Assert(threw, "Use after dispose should throw.");
                    })
                });
        }

        private static async Task<string> ReadAtLeastAsync(NetworkStream stream, int messages, CancellationToken token)
        {
            StringBuilder sb = new StringBuilder();
            byte[] buffer = new byte[4096];
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 5000)
            {
                string text = sb.ToString();
                if (text.Split(new[] { "hello " }, StringSplitOptions.None).Length > messages) return text;
                using (CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    cts.CancelAfter(1000);
                    try
                    {
                        int read = await stream.ReadAsync(buffer, 0, buffer.Length, cts.Token).ConfigureAwait(false);
                        if (read == 0) break;
                        sb.Append(Encoding.UTF8.GetString(buffer, 0, read));
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }
            }

            return sb.ToString();
        }

        #endregion

        #region Telemetry

        private static TestSuiteDescriptor TelemetrySuite()
        {
            string suiteId = "telemetry";
            return new TestSuiteDescriptor(
                suiteId,
                "Metrics and traces",
                new List<TestCaseDescriptor>
                {
                    new TestCaseDescriptor(suiteId, "metrics_are_emitted", "Counters, histogram and pending gauge are emitted per target", async token =>
                    {
                        string ok = "ok-" + Guid.NewGuid().ToString("N");
                        string bad = "bad-" + Guid.NewGuid().ToString("N");
                        ConcurrentDictionary<string, double> totals = new ConcurrentDictionary<string, double>();
                        long pendingObserved = -1;

                        using (MeterListener listener = new MeterListener())
                        {
                            listener.InstrumentPublished = (instrument, l) =>
                            {
                                if (instrument.Meter.Name == AuditLogTelemetry.MeterName) l.EnableMeasurementEvents(instrument);
                            };

                            void OnMeasurement(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object>> tags)
                            {
                                string target = null;
                                foreach (KeyValuePair<string, object> tag in tags) if (tag.Key == "target") target = tag.Value as string;
                                if (instrument.Name == AuditLogTelemetry.PendingEntries) { Interlocked.Exchange(ref pendingObserved, (long)value); return; }
                                if (target != ok && target != bad && instrument.Name != AuditLogTelemetry.EventsAdded) return;
                                totals.AddOrUpdate(instrument.Name + "|" + target, value, (k, v) => v + value);
                            }

                            listener.SetMeasurementEventCallback<long>((i, v, t, s) => OnMeasurement(i, v, t));
                            listener.SetMeasurementEventCallback<double>((i, v, t, s) => OnMeasurement(i, v, t));
                            listener.Start();

                            using (ManualAuditLog m = new ManualAuditLog())
                            {
                                m.Log.AddTarget(new AuditLogTarget(ok, e => true));
                                m.Log.AddTarget(new AuditLogTarget(bad, e => false));
                                m.Log.AddEvent(new AuditLogEntry(), null, 2);
                                m.Log.AddEvent(new AuditLogEntry(), new[] { m.Log.Targets[0].GUID });

                                listener.RecordObservableInstruments();
                                Assert(Interlocked.Read(ref pendingObserved) == 3, "Pending gauge should report 3, saw " + pendingObserved + ".");

                                await m.Log.FlushAsync(token).ConfigureAwait(false);
                            }
                        }

                        double Get(string key) => totals.TryGetValue(key, out double v) ? v : 0;
                        Assert(Get(AuditLogTelemetry.EventsAdded + "|") >= 2, "events.added.");
                        Assert(Get(AuditLogTelemetry.DeliveriesSucceeded + "|" + ok) == 2, "deliveries.succeeded.");
                        Assert(Get(AuditLogTelemetry.DeliveriesFailed + "|" + bad) == 2, "deliveries.failed.");
                        Assert(Get(AuditLogTelemetry.EntriesEvicted + "|" + bad) == 1, "entries.evicted.");
                        Assert(totals.Keys.Any(k => k.StartsWith(AuditLogTelemetry.DeliveryDuration + "|" + ok)), "delivery.duration.");
                    }),
                    new TestCaseDescriptor(suiteId, "deliveries_are_traced", "Each delivery produces an activity with event and target tags and an error status on failure", async token =>
                    {
                        string name = "traced-" + Guid.NewGuid().ToString("N");
                        ConcurrentQueue<Activity> activities = new ConcurrentQueue<Activity>();
                        using (ActivityListener listener = new ActivityListener
                        {
                            ShouldListenTo = s => s.Name == AuditLogTelemetry.ActivitySourceName,
                            Sample = (ref ActivityCreationOptions<ActivityContext> o) => ActivitySamplingResult.AllDataAndRecorded,
                            ActivityStopped = a => { if ((string)a.GetTagItem("openauditlog.target.name") == name) activities.Enqueue(a); }
                        })
                        {
                            ActivitySource.AddActivityListener(listener);
                            using (ManualAuditLog m = new ManualAuditLog())
                            {
                                int calls = 0;
                                m.Log.AddTarget(new AuditLogTarget(name, e => Interlocked.Increment(ref calls) > 1));
                                string guid = m.Log.AddEvent(new AuditLogEntry());
                                await m.Log.FlushAsync(token).ConfigureAwait(false);

                                Activity[] list = activities.ToArray();
                                Assert(list.Length == 2, "Two delivery activities expected, saw " + list.Length + ".");
                                Assert(list.All(a => a.OperationName == "OpenAuditLog.Deliver" && (string)a.GetTagItem("openauditlog.event.guid") == guid), "Activity name and tags.");
                                Assert(list[0].Status == ActivityStatusCode.Error && list[1].Status == ActivityStatusCode.Ok, "Statuses should reflect failure then success.");
                                Assert((int)list[1].GetTagItem("openauditlog.attempt") == 2, "Attempt tag.");
                            }
                        }
                    })
                });
        }

        #endregion

        #region Logging

        private static TestSuiteDescriptor LoggingSuite()
        {
            string suiteId = "logging";
            return new TestSuiteDescriptor(
                suiteId,
                "Structured and simple logging",
                new List<TestCaseDescriptor>
                {
                    new TestCaseDescriptor(suiteId, "ilogger_receives_levels", "An ILoggerFactory receives messages at appropriate levels", async token =>
                    {
                        CapturingLoggerFactory factory = new CapturingLoggerFactory();
                        using (AuditLog log = new AuditLog(TestOptions.Manual(), new InMemoryAuditLogStore(), factory))
                        {
                            log.AddTarget(new AuditLogTarget("t", e => false));
                            log.AddEvent(new AuditLogEntry(), null, 1);
                            await log.FlushAsync(token).ConfigureAwait(false);
                        }

                        Assert(factory.Categories.Contains("OpenAuditLog"), "Logger category.");
                        Assert(factory.Messages.Any(m => m.Key == LogLevel.Information && m.Value.Contains("added target")), "Information message.");
                        Assert(factory.Messages.Any(m => m.Key == LogLevel.Warning && m.Value.Contains("failed for entry")), "Warning message.");
                        Assert(factory.Messages.Any(m => m.Key == LogLevel.Error && m.Value.Contains("moved to dead letters")), "Error message.");
                    }),
                    new TestCaseDescriptor(suiteId, "simple_logger_has_header", "The simple logger receives prefixed messages including exceptions", async token =>
                    {
                        ConcurrentQueue<string> lines = new ConcurrentQueue<string>();
                        using (ManualAuditLog m = new ManualAuditLog())
                        {
                            m.Log.Logger = lines.Enqueue;
                            m.Log.AddTarget(new AuditLogTarget("t", e => throw new InvalidOperationException("kaboom")));
                            m.Log.AddEvent(new AuditLogEntry(), null, 1);
                            await m.Log.FlushAsync(token).ConfigureAwait(false);
                        }

                        Assert(lines.All(l => l.StartsWith("[OpenAuditLog] ")), "Header prefix.");
                        Assert(lines.Any(l => l.Contains("InvalidOperationException: kaboom")), "Exception details.");
                    })
                });
        }

        #endregion

        #region Dependency injection

        private static TestSuiteDescriptor DependencyInjectionSuite()
        {
            string suiteId = "dependency-injection";
            return new TestSuiteDescriptor(
                suiteId,
                "Microsoft.Extensions.DependencyInjection integration",
                new List<TestCaseDescriptor>
                {
                    new TestCaseDescriptor(suiteId, "registers_singleton_with_targets", "AddOpenAuditLog registers one singleton for AuditLog and IAuditLog with configured targets", async token =>
                    {
                        InMemoryAuditLogStore store = new InMemoryAuditLogStore();
                        CapturingLoggerFactory loggers = new CapturingLoggerFactory();
                        ConcurrentQueue<string> got = new ConcurrentQueue<string>();

                        ServiceCollection services = new ServiceCollection();
                        services.AddSingleton<ILoggerFactory>(loggers);
                        services.AddSingleton(got);
                        services.AddOpenAuditLog(o => { o.StartEmitter = false; o.MaxAttempts = 7; })
                            .UseStore(_ => store)
                            .AddTarget(new AuditLogTarget("instance", e => true))
                            .AddTarget(sp => new AuditLogTarget("factory", e => { sp.GetRequiredService<ConcurrentQueue<string>>().Enqueue(e.Type); return true; }));

                        using (ServiceProvider provider = services.BuildServiceProvider())
                        {
                            AuditLog log = provider.GetRequiredService<AuditLog>();
                            Assert(ReferenceEquals(log, provider.GetRequiredService<IAuditLog>()), "Same singleton for both registrations.");
                            Assert(ReferenceEquals(log.Store, store), "Custom store used.");
                            Assert(log.MaxAttempts == 7 && log.Targets.Count == 2, "Options and targets applied.");
                            Assert(loggers.Categories.Contains("OpenAuditLog"), "Container logger factory used.");

                            log.AddEvent(new AuditLogEntry { Type = "DI" });
                            await log.FlushAsync(token).ConfigureAwait(false);
                            Assert(got.SequenceEqual(new[] { "DI" }), "Factory target delivers.");
                        }

                        Assert(store.CountPending(null) == 0, "Store remains usable after the container disposes the log.");
                    }),
                    new TestCaseDescriptor(suiteId, "binds_configuration", "Options bind from IConfiguration, with a callback for delegate-typed options", _ =>
                    {
                        IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
                        {
                            ["OpenAuditLog:DatabaseFilename"] = "ignored.db",
                            ["OpenAuditLog:IntervalMs"] = "250",
                            ["OpenAuditLog:BatchSize"] = "25",
                            ["OpenAuditLog:MaxAttempts"] = "9",
                            ["OpenAuditLog:StartEmitter"] = "false",
                            ["OpenAuditLog:RetainHistory"] = "true",
                            ["OpenAuditLog:HistoryRetention"] = "7.00:00:00",
                            ["OpenAuditLog:PreserveOrder"] = "false",
                            ["OpenAuditLog:Retry:InitialDelayMs"] = "500",
                            ["OpenAuditLog:Integrity:Enabled"] = "true",
                            ["OpenAuditLog:Integrity:Key"] = "k"
                        }).Build();

                        ServiceCollection services = new ServiceCollection();
                        services.AddOpenAuditLog(config.GetSection("OpenAuditLog"), o => o.Redactor = e => e).UseStore(_ => new InMemoryAuditLogStore());

                        using (ServiceProvider provider = services.BuildServiceProvider())
                        {
                            AuditLogOptions o = provider.GetRequiredService<IAuditLog>() is AuditLog log ? log.Options : null;
                            Assert(o.IntervalMs == 250 && o.BatchSize == 25 && o.MaxAttempts == 9, "Numeric options bound.");
                            Assert(!o.StartEmitter && o.RetainHistory && !o.PreserveOrder, "Boolean options bound.");
                            Assert(o.HistoryRetention == TimeSpan.FromDays(7) && o.Retry.InitialDelayMs == 500, "Nested and TimeSpan options bound.");
                            Assert(o.Integrity.Enabled && o.Integrity.Key == "k" && o.Redactor != null, "Integrity and callback applied.");
                        }
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "default_store_is_sqlite", "Without a registered store the singleton uses SQLite at DatabaseFilename", _ =>
                    {
                        string path = TempDatabase.CreatePath();
                        try
                        {
                            ServiceCollection services = new ServiceCollection();
                            services.AddOpenAuditLog(o => { o.DatabaseFilename = path; o.StartEmitter = false; });
                            AuditLog log;
                            using (ServiceProvider provider = services.BuildServiceProvider())
                            {
                                log = provider.GetRequiredService<AuditLog>();
                                Assert(log.Store is SqliteAuditLogStore s && s.Filename == path, "SQLite store expected.");
                            }

                            AssertThrows<ObjectDisposedException>(() => log.AddEvent(new AuditLogEntry()), "The container disposes the singleton.");
                        }
                        finally
                        {
                            TempDatabase.DeleteWithRetry(path);
                        }
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "failing_target_factory_disposes_log", "A throwing target factory surfaces the error", _ =>
                    {
                        ServiceCollection services = new ServiceCollection();
                        services.AddOpenAuditLog(o => o.StartEmitter = false)
                            .UseStore(_ => new InMemoryAuditLogStore())
                            .AddTarget(sp => throw new InvalidOperationException("no target"));
                        using (ServiceProvider provider = services.BuildServiceProvider())
                        {
                            AssertThrows<InvalidOperationException>(() => provider.GetRequiredService<IAuditLog>(), "Factory failure should propagate.");
                        }
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "argument_validation", "Registration helpers validate arguments", _ =>
                    {
                        ServiceCollection services = new ServiceCollection();
                        IOpenAuditLogBuilder builder = services.AddOpenAuditLog();
                        AssertThrows<ArgumentNullException>(() => ((IServiceCollection)null).AddOpenAuditLog(), "Null services.");
                        AssertThrows<ArgumentNullException>(() => services.AddOpenAuditLog((IConfiguration)null), "Null configuration.");
                        AssertThrows<ArgumentNullException>(() => ((IServiceCollection)null).AddOpenAuditLog(new ConfigurationBuilder().Build()), "Null services with configuration.");
                        AssertThrows<ArgumentNullException>(() => builder.AddTarget((Func<IServiceProvider, AuditLogTarget>)null), "Null factory.");
                        AssertThrows<ArgumentNullException>(() => builder.AddTarget((AuditLogTarget)null), "Null target.");
                        AssertThrows<ArgumentNullException>(() => ((IOpenAuditLogBuilder)null).AddTarget(sp => null), "Null builder.");
                        AssertThrows<ArgumentNullException>(() => builder.UseStore(null), "Null store factory.");
                        AssertThrows<ArgumentNullException>(() => ((IOpenAuditLogBuilder)null).UseStore(sp => null), "Null builder for store.");
                        AssertThrows<ArgumentNullException>(() => new AuditLogTargetRegistration(null), "Null registration.");
                        Assert(builder.Services == services, "Builder exposes services.");
                        return Task.CompletedTask;
                    })
                });
        }

        #endregion

        #region Internals

        private static TestSuiteDescriptor InternalsSuite()
        {
            string suiteId = "internals";
            return new TestSuiteDescriptor(
                suiteId,
                "Internal helpers",
                new List<TestCaseDescriptor>
                {
                    new TestCaseDescriptor(suiteId, "date_helpers", "Date helpers normalize to UTC and parse every persisted format", _ =>
                    {
                        DateTime utc = new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(1234560);
                        Assert(Common.FormatDate(utc) == "2030-01-02 03:04:05.123456", "Format.");
                        Assert(Common.ParseDate("2030-01-02 03:04:05.123456") == utc, "Round trip.");
                        Assert(Common.ParseDate("2030-01-02 03:04:05").Kind == DateTimeKind.Utc, "Seconds precision parses as UTC.");
                        Assert(Common.ParseDate("2030-01-02T03:04:05.1234567Z") == utc.AddTicks(7), "ISO 8601.");
                        Assert(Common.ParseDate("01/02/2030 03:04:05") == new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc), "Fallback parse.");
                        AssertThrows<ArgumentNullException>(() => Common.ParseDate(null), "Null.");
                        Assert(Common.ToUtc(DateTime.SpecifyKind(utc, DateTimeKind.Unspecified)) == utc, "Unspecified is assumed UTC.");
                        DateTime local = utc.ToLocalTime();
                        Assert(Common.ToUtc(local) == utc, "Local is converted.");
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "string_helpers", "Hex and truncate helpers", _ =>
                    {
                        Assert(Common.ToHex(new byte[] { 0, 15, 255 }) == "000fff", "Hex.");
                        Assert(Common.ToHex(null) == null, "Null hex.");
                        Assert(Common.Truncate("abcdef", 3) == "abc" && Common.Truncate("ab", 3) == "ab" && Common.Truncate(null, 3) == null, "Truncate.");
                        return Task.CompletedTask;
                    }),
                    new TestCaseDescriptor(suiteId, "model_clone_is_independent", "AuditLogModel.Clone produces an independent copy", _ =>
                    {
                        AuditLogModel a = new AuditLogModel { Type = "A", Attempts = 1 };
                        AuditLogModel b = a.Clone();
                        b.Type = "B";
                        b.Attempts = 2;
                        Assert(a.Type == "A" && a.Attempts == 1 && b.GUID == a.GUID, "Clone should be independent.");
                        return Task.CompletedTask;
                    })
                });
        }

        #endregion
    }
}
