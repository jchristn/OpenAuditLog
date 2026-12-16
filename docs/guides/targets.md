# Targets

A target receives each event and reports whether it accepted it. Returning `false`, throwing, or exceeding the target's `Timeout` counts as a failed attempt, and the event is retried with backoff.

> **Give targets stable GUIDs.** Pending records are stored against the target GUID. If a target gets a new random GUID on every start, records written before a restart are never delivered (see `GetOrphanedTargetGuids` and `PurgeOrphanedEntries`). Every constructor below accepts a `guid`.

## Custom targets

### Synchronous

```csharp
log.AddTarget(new AuditLogTarget("console-guid", "console", entry =>
{
    Console.WriteLine(entry.ToJson());
    return true;
}));
```

### Asynchronous

```csharp
var target = AuditLogTarget.FromAsync("queue-guid", "queue", async (entry, token) =>
{
    await queueClient.SendAsync(entry.ToJson(), token);
    return true;
});
target.Timeout = TimeSpan.FromSeconds(10);
log.AddTarget(target);
```

When `Timeout` is set, the send runs on the thread pool, so even a target that blocks synchronously is held to it. The target's cancellation token is cancelled at the timeout. A target that ignores the token keeps running in the background. Until that send finishes, `HasAbandonedDelivery` is `true` and the audit log does not start another delivery to the target, so a later event can never overtake it. Honour the token to free the target promptly. The built-in network targets default to a 30-second `Timeout`.

### Derived class

```csharp
public sealed class KafkaTarget : AuditLogTarget
{
    private readonly IProducer<string, string> _Producer;

    public KafkaTarget(IProducer<string, string> producer) : base("kafka-guid", "kafka")
    {
        _Producer = producer;
    }

    protected override bool CanDeliver => true;

    protected override async Task<bool> SendAsync(AuditLogEntry entry, CancellationToken token)
    {
        await _Producer.ProduceAsync("audit", new Message<string, string> { Key = entry.GUID, Value = entry.ToJson() }, token);
        return true;
    }
}
```

Delivery is at-least-once, so make targets idempotent where possible, for example by using `entry.GUID` as a message key or document ID.

## What a target receives

`entry.TargetGUID` is the receiving target's GUID. `Identity`, `Source`, `Target`, `Resource` and `Metadata` arrive as `System.Text.Json.JsonElement` values (the JSON that was stored). Serialize them with `entry.ToJson()`, or read them with the `JsonElement` API. When integrity is enabled, `Sequence`, `Hash` and `PreviousHash` are populated.

## Built-in targets

All built-in targets live in `OpenAuditLog.Targets` and implement `IDisposable`. The HTTP targets accept an `HttpClient` (for example from `IHttpClientFactory`). If you don't pass one, the target creates its own and disposes it with the target. `AuditLog` does not dispose targets.

### WebhookTarget

POSTs each event as JSON. Any 2xx response is a success.

```csharp
var hook = new WebhookTarget("siem", new Uri("https://siem.example.com/ingest"), httpClient, guid: "siem");
hook.Headers["Authorization"] = "Bearer " + token;
hook.Serializer = e => AuditLogFormatters.ToOcsfJson(e);   // optional: send OCSF instead of raw JSON
hook.Method = HttpMethod.Put;                               // optional
```

### SplunkHecTarget

Sends the HTTP Event Collector envelope (`time`, `host`, `source`, `sourcetype`, `index`, `event`) with `Authorization: Splunk <token>`.

```csharp
var splunk = new SplunkHecTarget("splunk", new Uri("https://splunk.example.com:8088/services/collector/event"),
    hecToken, guid: "splunk") { Index = "audit", SourceType = "myapp:audit" };
```

### ElasticsearchTarget

Indexes each event with `PUT {index}/_create/{GUID}` and adds an `@timestamp` field. Because the event GUID is the document ID, a redelivered event returns `409 Conflict`, which counts as success, so retries never create duplicates. Works with Elasticsearch and OpenSearch.

```csharp
var es = new ElasticsearchTarget("es", new Uri("https://es.example.com:9200/"), "audit-events", guid: "es")
{
    ApiKey = apiKey                // or Username / Password for basic authentication
};
```

### JsonFileTarget

Appends one JSON object per line and flushes to disk before reporting success. When the active file `{prefix}.jsonl` would exceed `MaxFileBytes` (default 100 MiB), it is renamed with a timestamp, and only the newest `MaxFiles` rotated files are kept (default 10; `0` keeps all).

```csharp
var file = new JsonFileTarget("file", "/var/log/myapp", "audit", guid: "file") { MaxFileBytes = 50 * 1024 * 1024, MaxFiles = 30 };
```

### SyslogTarget

Sends RFC 5424 messages with facility 13 (log audit) by default. Severity is Warning for `Denied` and `Failure`, and Informational otherwise. The message body is a CEF line by default.

```csharp
var udp = new SyslogTarget("syslog", "siem.example.com", 514, SyslogTransport.Udp, guid: "syslog");
var tcp = new SyslogTarget("syslog-tcp", "siem.example.com", 6514, SyslogTransport.Tcp, guid: "syslog-tcp")
{
    Formatter = e => AuditLogFormatters.ToOcsfJson(e),
    AppName = "myapp"
};
```

UDP is fire-and-forget: a send that leaves the host counts as delivered. TCP uses octet-counting framing (RFC 6587) and reconnects after an error. TLS is not built in; terminate TLS with a local relay such as rsyslog or stunnel, or write a custom target.

## Formatters

`OpenAuditLog.Formatting.AuditLogFormatters` converts entries for SIEM ingestion:

- `ToCef(entry, vendor, product, version)` produces an ArcSight CEF:0 line. Severity is 7 for Denied, 5 for Failure and 3 otherwise. The GUID maps to `externalId`, identity to `suser`, and source, target, resource and metadata to `cs1` through `cs4`, with the hash chain in `cs5`/`cs6` and `cn1`.
- `ToOcsf(entry)` / `ToOcsfJson(entry)` map the entry to an OCSF 1.3 API Activity event (class 6003), with fields that have no direct equivalent under `unmapped`.
