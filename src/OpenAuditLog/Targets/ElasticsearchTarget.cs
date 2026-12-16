namespace OpenAuditLog.Targets
{
    using System;
    using System.Net;
    using System.Net.Http;
    using System.Net.Http.Headers;
    using System.Text;
    using System.Text.Json;
    using System.Text.Json.Nodes;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Indexes each entry into Elasticsearch or OpenSearch using the event GUID as the document id.  Writes use
    /// <c>_create</c>, so a redelivered event (at-least-once) that already exists is treated as success rather than duplicated.
    /// </summary>
    public class ElasticsearchTarget : HttpAuditLogTarget
    {
        #region Public-Members

        /// <summary>
        /// Cluster base URL, for example <c>https://localhost:9200/</c>.
        /// </summary>
        public Uri BaseUrl { get; }

        /// <summary>
        /// Index name.
        /// </summary>
        public string IndexName { get; }

        /// <summary>
        /// API key for <c>Authorization: ApiKey</c>.  Mutually exclusive with basic credentials.
        /// </summary>
        public string ApiKey { get; set; } = null;

        /// <summary>
        /// Basic authentication username.
        /// </summary>
        public string Username { get; set; } = null;

        /// <summary>
        /// Basic authentication password.
        /// </summary>
        public string Password { get; set; } = null;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="name">Name.</param>
        /// <param name="baseUrl">Cluster base URL.</param>
        /// <param name="indexName">Index name (lower case).</param>
        /// <param name="client">HTTP client; when null one is created and disposed with the target.</param>
        /// <param name="guid">GUID; generated when null.  Use a stable value so pending entries survive restarts.</param>
        public ElasticsearchTarget(string name, Uri baseUrl, string indexName, HttpClient client = null, string guid = null)
            : base(guid, name, client)
        {
            if (baseUrl == null) throw new ArgumentNullException(nameof(baseUrl));
            BaseUrl = baseUrl.AbsoluteUri.EndsWith("/", StringComparison.Ordinal) ? baseUrl : new Uri(baseUrl.AbsoluteUri + "/");
            if (String.IsNullOrEmpty(indexName)) throw new ArgumentNullException(nameof(indexName));
            IndexName = indexName;
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Build the document for an entry.  Adds an <c>@timestamp</c> field.
        /// </summary>
        /// <param name="entry">Entry.</param>
        /// <returns>JSON.</returns>
        public static string BuildDocument(AuditLogEntry entry)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));

            JsonObject doc = JsonSerializer.SerializeToNode(entry, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }).AsObject();
            doc["@timestamp"] = Common.ToUtc(entry.CreatedUtc).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            return doc.ToJsonString();
        }

        #endregion

        #region Protected-Methods

        /// <inheritdoc />
        protected override void ConfigureRequest(HttpRequestMessage request)
        {
            if (!String.IsNullOrEmpty(ApiKey))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("ApiKey", ApiKey);
            }
            else if (!String.IsNullOrEmpty(Username))
            {
                string raw = Convert.ToBase64String(Encoding.UTF8.GetBytes(Username + ":" + (Password ?? "")));
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", raw);
            }
        }

        /// <inheritdoc />
        protected override async Task<bool> SendAsync(AuditLogEntry entry, CancellationToken token)
        {
            Uri uri = new Uri(BaseUrl, Uri.EscapeDataString(IndexName) + "/_create/" + Uri.EscapeDataString(entry.GUID));

            using (HttpResponseMessage response = await SendJsonAsync(HttpMethod.Put, uri, BuildDocument(entry), token).ConfigureAwait(false))
            {
                if (response.IsSuccessStatusCode) return true;
                if (response.StatusCode == HttpStatusCode.Conflict) return true; // already indexed by an earlier attempt
                throw await FailureAsync(response).ConfigureAwait(false);
            }
        }

        #endregion
    }
}
