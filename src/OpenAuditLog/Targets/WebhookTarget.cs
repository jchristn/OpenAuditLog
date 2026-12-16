namespace OpenAuditLog.Targets
{
    using System;
    using System.Net.Http;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// POSTs each entry as JSON to a URL.  A 2xx response is a success.
    /// </summary>
    public class WebhookTarget : HttpAuditLogTarget
    {
        #region Public-Members

        /// <summary>
        /// Destination URL.
        /// </summary>
        public Uri Url { get; }

        /// <summary>
        /// HTTP method.  Default POST.
        /// </summary>
        public HttpMethod Method { get; set; } = HttpMethod.Post;

        /// <summary>
        /// Body serializer.  Default: the entry as compact JSON.  For example use <c>e => AuditLogFormatters.ToOcsfJson(e)</c>.
        /// </summary>
        public Func<AuditLogEntry, string> Serializer { get; set; } = e => Common.SerializeJson(e, false);

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="name">Name.</param>
        /// <param name="url">Destination URL.</param>
        /// <param name="client">HTTP client; when null one is created and disposed with the target.</param>
        /// <param name="guid">GUID; generated when null.  Use a stable value so pending entries survive restarts.</param>
        public WebhookTarget(string name, Uri url, HttpClient client = null, string guid = null)
            : base(guid, name, client)
        {
            Url = url ?? throw new ArgumentNullException(nameof(url));
        }

        #endregion

        #region Protected-Methods

        /// <inheritdoc />
        protected override async Task<bool> SendAsync(AuditLogEntry entry, CancellationToken token)
        {
            using (HttpResponseMessage response = await SendJsonAsync(Method, Url, Serializer(entry), token).ConfigureAwait(false))
            {
                if (response.IsSuccessStatusCode) return true;
                throw await FailureAsync(response).ConfigureAwait(false);
            }
        }

        #endregion
    }
}
