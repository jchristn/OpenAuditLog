namespace OpenAuditLog.Targets
{
    using System;
    using System.Collections.Generic;
    using System.Net.Http;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Base class for targets that deliver over HTTP.  A 2xx response is a success; anything else, or a network error, is a failed attempt.
    /// </summary>
    public abstract class HttpAuditLogTarget : AuditLogTarget, IDisposable
    {
        #region Public-Members

        /// <summary>
        /// Additional request headers.
        /// </summary>
        public IDictionary<string, string> Headers { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        #endregion

        #region Protected-Members

        /// <summary>
        /// HTTP client.
        /// </summary>
        protected HttpClient Client { get; }

        #endregion

        #region Private-Members

        private readonly bool _OwnsClient;
        private bool _Disposed = false;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="guid">GUID; generated when null.  Use a stable value so pending entries survive restarts.</param>
        /// <param name="name">Name.</param>
        /// <param name="client">HTTP client; when null one is created and disposed with the target.</param>
        protected HttpAuditLogTarget(string guid, string name, HttpClient client)
            : base(guid, name)
        {
            // Bound each delivery so a hung endpoint cannot hold this target for HttpClient's 100 second default.
            Timeout = TimeSpan.FromSeconds(30);

            if (client == null)
            {
                Client = new HttpClient();
                _OwnsClient = true;
            }
            else
            {
                Client = client;
            }
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Dispose the HTTP client if this target created it.
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        #endregion

        #region Protected-Methods

        /// <inheritdoc />
        protected internal override bool CanDeliver
        {
            get { return true; }
        }

        /// <summary>
        /// Send a JSON body.
        /// </summary>
        /// <param name="method">HTTP method.</param>
        /// <param name="uri">URI.</param>
        /// <param name="json">Body.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Response; the caller disposes it.</returns>
        protected async Task<HttpResponseMessage> SendJsonAsync(HttpMethod method, Uri uri, string json, CancellationToken token)
        {
            using (HttpRequestMessage request = new HttpRequestMessage(method, uri))
            {
                request.Content = new StringContent(json ?? String.Empty, Encoding.UTF8, "application/json");
                foreach (KeyValuePair<string, string> header in Headers)
                {
                    if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value))
                        request.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }

                ConfigureRequest(request);
                return await Client.SendAsync(request, token).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Hook to add authentication or other per-request settings.
        /// </summary>
        /// <param name="request">Request.</param>
        protected virtual void ConfigureRequest(HttpRequestMessage request)
        {
        }

        /// <summary>
        /// Build an exception describing an unsuccessful response, including a truncated body.
        /// </summary>
        /// <param name="response">Response.</param>
        /// <returns>Exception.</returns>
        protected static async Task<Exception> FailureAsync(HttpResponseMessage response)
        {
            string body = null;
            try
            {
                body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            }
            catch
            {
            }

            return new HttpRequestException("HTTP " + (int)response.StatusCode + " " + response.ReasonPhrase +
                (String.IsNullOrEmpty(body) ? "" : ": " + Common.Truncate(body, 512)));
        }

        /// <summary>
        /// Dispose.
        /// </summary>
        /// <param name="disposing">Disposing.</param>
        protected virtual void Dispose(bool disposing)
        {
            if (_Disposed) return;
            _Disposed = true;
            if (disposing && _OwnsClient) Client.Dispose();
        }

        #endregion
    }
}
