namespace OpenAuditLog.Targets
{
    using System;
    using System.Globalization;
    using System.Net.Sockets;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using OpenAuditLog.Formatting;

    /// <summary>
    /// Syslog transport.
    /// </summary>
    public enum SyslogTransport
    {
        /// <summary>
        /// UDP (RFC 5426).  Fire-and-forget: delivery cannot be confirmed.
        /// </summary>
        Udp,

        /// <summary>
        /// TCP with octet-counting framing (RFC 6587).  A delivery succeeds once the message is written to the socket.
        /// </summary>
        Tcp
    }

    /// <summary>
    /// Sends each entry as an RFC 5424 syslog message.  The message body is a CEF line by default, which most SIEMs parse natively.
    /// </summary>
    public class SyslogTarget : AuditLogTarget, IDisposable
    {
        #region Public-Members

        /// <summary>
        /// Syslog server host.
        /// </summary>
        public string Host { get; }

        /// <summary>
        /// Syslog server port.
        /// </summary>
        public int Port { get; }

        /// <summary>
        /// Transport.
        /// </summary>
        public SyslogTransport Transport { get; }

        /// <summary>
        /// Facility code (0-23).  Default 13, "log audit".
        /// </summary>
        public int Facility
        {
            get { return _Facility; }
            set
            {
                if (value < 0 || value > 23) throw new ArgumentOutOfRangeException(nameof(Facility));
                _Facility = value;
            }
        }

        /// <summary>
        /// APP-NAME field.
        /// </summary>
        public string AppName { get; set; } = "OpenAuditLog";

        /// <summary>
        /// HOSTNAME field.
        /// </summary>
        public string LocalHostname { get; set; } = Environment.MachineName;

        /// <summary>
        /// Message body formatter.  Default: <see cref="AuditLogFormatters.ToCef(AuditLogEntry, string, string, string)"/>.
        /// </summary>
        public Func<AuditLogEntry, string> Formatter { get; set; } = e => AuditLogFormatters.ToCef(e);

        #endregion

        #region Private-Members

        private int _Facility = 13;
        private readonly SemaphoreSlim _SendLock = new SemaphoreSlim(1, 1);
        private UdpClient _Udp = null;
        private TcpClient _Tcp = null;
        private NetworkStream _TcpStream = null;
        private bool _Disposed = false;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="name">Name.</param>
        /// <param name="host">Syslog server host.</param>
        /// <param name="port">Syslog server port.</param>
        /// <param name="transport">Transport.</param>
        /// <param name="guid">GUID; generated when null.  Use a stable value so pending entries survive restarts.</param>
        public SyslogTarget(string name, string host, int port = 514, SyslogTransport transport = SyslogTransport.Udp, string guid = null)
            : base(guid, name)
        {
            if (String.IsNullOrEmpty(host)) throw new ArgumentNullException(nameof(host));
            if (port < 1 || port > 65535) throw new ArgumentOutOfRangeException(nameof(port));
            Host = host;
            Port = port;
            Transport = transport;

            // TCP connects cannot be cancelled on every framework; bound each delivery instead.
            Timeout = TimeSpan.FromSeconds(30);
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Build the RFC 5424 message for an entry.
        /// </summary>
        /// <param name="entry">Entry.</param>
        /// <returns>Message, without transport framing.</returns>
        public string BuildMessage(AuditLogEntry entry)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));

            int severity = entry.Result == EventResult.Denied || entry.Result == EventResult.Failure ? 4 : 6;
            int pri = (_Facility * 8) + severity;

            StringBuilder sb = new StringBuilder();
            sb.Append('<').Append(pri.ToString(CultureInfo.InvariantCulture)).Append(">1 ")
              .Append(Common.ToUtc(entry.CreatedUtc).ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture)).Append(' ')
              .Append(Field(LocalHostname, 255)).Append(' ')
              .Append(Field(AppName, 48)).Append(' ')
              .Append('-').Append(' ')
              .Append(Field(entry.Type, 32)).Append(' ')
              .Append('-').Append(' ')
              .Append(Formatter(entry));
            return sb.ToString();
        }

        /// <summary>
        /// Close sockets.
        /// </summary>
        public void Dispose()
        {
            _Disposed = true;
            CloseTcp();
            _Udp?.Dispose();
            _Udp = null;
        }

        #endregion

        #region Protected-Methods

        /// <inheritdoc />
        protected internal override bool CanDeliver
        {
            get { return true; }
        }

        /// <inheritdoc />
        protected override async Task<bool> SendAsync(AuditLogEntry entry, CancellationToken token)
        {
            if (_Disposed) throw new ObjectDisposedException(nameof(SyslogTarget));

            byte[] message = Encoding.UTF8.GetBytes(BuildMessage(entry));

            await _SendLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (Transport == SyslogTransport.Udp)
                {
                    if (_Udp == null) _Udp = new UdpClient();
                    await _Udp.SendAsync(message, message.Length, Host, Port).ConfigureAwait(false);
                    return true;
                }

                byte[] prefix = Encoding.ASCII.GetBytes(message.Length.ToString(CultureInfo.InvariantCulture) + " ");

                try
                {
                    if (_TcpStream == null)
                    {
                        _Tcp = new TcpClient();
                        await _Tcp.ConnectAsync(Host, Port).ConfigureAwait(false);
                        _TcpStream = _Tcp.GetStream();
                    }

                    await _TcpStream.WriteAsync(prefix, 0, prefix.Length, token).ConfigureAwait(false);
                    await _TcpStream.WriteAsync(message, 0, message.Length, token).ConfigureAwait(false);
                    await _TcpStream.FlushAsync(token).ConfigureAwait(false);
                    return true;
                }
                catch
                {
                    // Drop the connection so the next attempt reconnects.
                    CloseTcp();
                    throw;
                }
            }
            finally
            {
                _SendLock.Release();
            }
        }

        #endregion

        #region Private-Methods

        private static string Field(string value, int maxLength)
        {
            if (String.IsNullOrEmpty(value)) return "-";
            StringBuilder sb = new StringBuilder();
            foreach (char c in value)
            {
                if (c > 32 && c < 127) sb.Append(c);
                if (sb.Length >= maxLength) break;
            }

            return sb.Length == 0 ? "-" : sb.ToString();
        }

        private void CloseTcp()
        {
            try { _TcpStream?.Dispose(); } catch { }
            try { _Tcp?.Dispose(); } catch { }
            _TcpStream = null;
            _Tcp = null;
        }

        #endregion
    }
}
