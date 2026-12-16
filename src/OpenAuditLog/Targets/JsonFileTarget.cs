namespace OpenAuditLog.Targets
{
    using System;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Appends each entry as one line of JSON (JSONL) to a file, flushing to disk before reporting success.  When the active
    /// file exceeds <see cref="MaxFileBytes"/> it is renamed with a timestamp and a new file is started; only the newest
    /// <see cref="MaxFiles"/> rotated files are kept.
    /// </summary>
    public class JsonFileTarget : AuditLogTarget
    {
        #region Public-Members

        /// <summary>
        /// Directory containing the files.
        /// </summary>
        public string Directory { get; }

        /// <summary>
        /// File name prefix.  The active file is <c>{prefix}.jsonl</c>.
        /// </summary>
        public string FilePrefix { get; }

        /// <summary>
        /// Full path of the active file.
        /// </summary>
        public string ActiveFile
        {
            get { return Path.Combine(Directory, FilePrefix + ".jsonl"); }
        }

        /// <summary>
        /// Size at which the active file is rotated.  Default 100 MiB.
        /// </summary>
        public long MaxFileBytes
        {
            get { return _MaxFileBytes; }
            set
            {
                if (value < 1) throw new ArgumentOutOfRangeException(nameof(MaxFileBytes));
                _MaxFileBytes = value;
            }
        }

        /// <summary>
        /// Rotated files to keep.  Zero keeps all.  Default 10.
        /// </summary>
        public int MaxFiles
        {
            get { return _MaxFiles; }
            set
            {
                if (value < 0) throw new ArgumentOutOfRangeException(nameof(MaxFiles));
                _MaxFiles = value;
            }
        }

        /// <summary>
        /// Line serializer.  Default: the entry as compact JSON.  Must not emit newlines.
        /// </summary>
        public Func<AuditLogEntry, string> Serializer { get; set; } = e => Common.SerializeJson(e, false);

        #endregion

        #region Private-Members

        private readonly SemaphoreSlim _FileLock = new SemaphoreSlim(1, 1);
        private long _MaxFileBytes = 100L * 1024 * 1024;
        private int _MaxFiles = 10;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="name">Name.</param>
        /// <param name="directory">Directory; created if missing.</param>
        /// <param name="filePrefix">File name prefix.</param>
        /// <param name="guid">GUID; generated when null.  Use a stable value so pending entries survive restarts.</param>
        public JsonFileTarget(string name, string directory, string filePrefix = "audit", string guid = null)
            : base(guid, name)
        {
            if (String.IsNullOrEmpty(directory)) throw new ArgumentNullException(nameof(directory));
            if (String.IsNullOrEmpty(filePrefix)) throw new ArgumentNullException(nameof(filePrefix));
            if (filePrefix.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new ArgumentException("Invalid file prefix.", nameof(filePrefix));

            Directory = directory;
            FilePrefix = filePrefix;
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
            string line = Serializer(entry);
            if (line == null) throw new InvalidOperationException("Serializer returned null.");
            line = line.Replace("\r", "").Replace("\n", " ");
            byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");

            await _FileLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                System.IO.Directory.CreateDirectory(Directory);
                RotateIfNeeded(bytes.Length);

                using (FileStream fs = new FileStream(ActiveFile, FileMode.Append, FileAccess.Write, FileShare.Read, 4096, FileOptions.None))
                {
                    await fs.WriteAsync(bytes, 0, bytes.Length, token).ConfigureAwait(false);
                    fs.Flush(true);
                }

                return true;
            }
            finally
            {
                _FileLock.Release();
            }
        }

        #endregion

        #region Private-Methods

        private void RotateIfNeeded(int incomingBytes)
        {
            FileInfo active = new FileInfo(ActiveFile);
            if (!active.Exists || active.Length + incomingBytes <= _MaxFileBytes || active.Length == 0) return;

            string stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
            string rotated = Path.Combine(Directory, FilePrefix + "." + stamp + ".jsonl");
            int suffix = 1;
            while (File.Exists(rotated))
            {
                rotated = Path.Combine(Directory, FilePrefix + "." + stamp + "-" + suffix.ToString(CultureInfo.InvariantCulture) + ".jsonl");
                suffix++;
            }

            File.Move(ActiveFile, rotated);

            if (_MaxFiles > 0)
            {
                string activeName = Path.GetFileName(ActiveFile);
                foreach (FileInfo old in new DirectoryInfo(Directory)
                    .GetFiles(FilePrefix + ".*.jsonl")
                    .Where(f => !String.Equals(f.Name, activeName, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(f => f.Name, StringComparer.Ordinal)
                    .Skip(_MaxFiles))
                {
                    try { old.Delete(); } catch (IOException) { }
                }
            }
        }

        #endregion
    }
}
