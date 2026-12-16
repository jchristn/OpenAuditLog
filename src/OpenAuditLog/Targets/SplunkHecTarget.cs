namespace OpenAuditLog.Targets
{
    using System;
    using System.Globalization;
    using System.Net.Http;
    using System.Net.Http.Headers;
    using System.Text.Json;
    using System.Text.Json.Nodes;
    using System.Threading;
    using System.Threading.Tasks;
    using OpenAuditLog.Formatting;

    /// <summary>
    /// Sends each entry to a Splunk HTTP Event Collector (HEC) endpoint, for example
    /// <c>https://splunk.example.com:8088/services/collector/event</c>.
    /// </summary>
    public class SplunkHecTarget : HttpAuditLogTarget
    {
        #region Public-Members

        /// <summary>
        /// HEC event endpoint.
        /// </summary>
        public Uri Endpoint { get; }

        /// <summary>
        /// Splunk index; null uses the token's default.
        /// </summary>
        public string Index { get; set; } = null;

        /// <summary>
        /// Source type.
        /// </summary>
        public string SourceType { get; set; } = "openauditlog";

        /// <summary>
        /// Source.
        /// </summary>
        public string Source { get; set; } = "OpenAuditLog";

        /// <summary>
        /// Host field; null lets Splunk assign it.
        /// </summary>
        public string Host { get; set; } = Environment.MachineName;

        #endregion

        #region Private-Members

        private readonly string _Token;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="name">Name.</param>
        /// <param name="endpoint">HEC event endpoint.</param>
        /// <param name="token">HEC token.</param>
        /// <param name="client">HTTP client; when null one is created and disposed with the target.</param>
        /// <param name="guid">GUID; generated when null.  Use a stable value so pending entries survive restarts.</param>
        public SplunkHecTarget(string name, Uri endpoint, string token, HttpClient client = null, string guid = null)
            : base(guid, name, client)
        {
            Endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
            if (String.IsNullOrEmpty(token)) throw new ArgumentNullException(nameof(token));
            _Token = token;
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Build the HEC payload for an entry.
        /// </summary>
        /// <param name="entry">Entry.</param>
        /// <returns>JSON.</returns>
        public string BuildPayload(AuditLogEntry entry)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));

            JsonObject payload = new JsonObject
            {
                ["time"] = JsonValue.Create(AuditLogFormatters.ToUnixMs(entry.CreatedUtc) / 1000.0),
                ["source"] = Source,
                ["sourcetype"] = SourceType,
                ["event"] = JsonSerializer.SerializeToNode(entry, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull })
            };

            if (!String.IsNullOrEmpty(Host)) payload["host"] = Host;
            if (!String.IsNullOrEmpty(Index)) payload["index"] = Index;
            return payload.ToJsonString();
        }

        #endregion

        #region Protected-Methods

        /// <inheritdoc />
        protected override void ConfigureRequest(HttpRequestMessage request)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Splunk", _Token);
        }

        /// <inheritdoc />
        protected override async Task<bool> SendAsync(AuditLogEntry entry, CancellationToken token)
        {
            using (HttpResponseMessage response = await SendJsonAsync(HttpMethod.Post, Endpoint, BuildPayload(entry), token).ConfigureAwait(false))
            {
                if (response.IsSuccessStatusCode) return true;
                throw await FailureAsync(response).ConfigureAwait(false);
            }
        }

        #endregion
    }
}
