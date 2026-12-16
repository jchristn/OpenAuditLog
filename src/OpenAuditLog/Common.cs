namespace OpenAuditLog
{
    using System;
    using System.Globalization;
    using System.Text;
    using System.Text.Json;
    using System.Text.Json.Serialization;

    /// <summary>
    /// Shared serialization and conversion helpers.
    /// </summary>
    public static class Common
    {
        #region Private-Members

        private static readonly JsonSerializerOptions _CompactOptions = new JsonSerializerOptions
        {
            WriteIndented = false,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        private static readonly JsonSerializerOptions _PrettyOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        private static readonly string[] _DateFormats = new string[]
        {
            DateFormat,
            "yyyy-MM-dd HH:mm:ss.fffffff",
            "yyyy-MM-dd HH:mm:ss.fff",
            "yyyy-MM-dd HH:mm:ss",
            "O"
        };

        #endregion

        #region Internal-Members

        /// <summary>
        /// Timestamp format used for persisted values.  Matches the format written by v1.x so existing databases remain readable and sortable.
        /// </summary>
        internal const string DateFormat = "yyyy-MM-dd HH:mm:ss.ffffff";

        #endregion

        #region Serialization

        /// <summary>
        /// Serialize an object to JSON, omitting null members.
        /// </summary>
        /// <param name="obj">Object to serialize.</param>
        /// <param name="pretty">True to produce indented output.</param>
        /// <returns>JSON string, or null if the object is null.</returns>
        public static string SerializeJson(object obj, bool pretty)
        {
            if (obj == null) return null;
            return JsonSerializer.Serialize(obj, pretty ? _PrettyOptions : _CompactOptions);
        }

        /// <summary>
        /// Deserialize JSON text.
        /// </summary>
        /// <typeparam name="T">Type.</typeparam>
        /// <param name="json">JSON text.</param>
        /// <returns>Instance.</returns>
        public static T DeserializeJson<T>(string json)
        {
            if (String.IsNullOrEmpty(json)) throw new ArgumentNullException(nameof(json));
            return JsonSerializer.Deserialize<T>(json);
        }

        /// <summary>
        /// Deserialize UTF-8 JSON bytes.
        /// </summary>
        /// <typeparam name="T">Type.</typeparam>
        /// <param name="data">UTF-8 JSON bytes.</param>
        /// <returns>Instance.</returns>
        public static T DeserializeJson<T>(byte[] data)
        {
            if (data == null || data.Length < 1) throw new ArgumentNullException(nameof(data));
            return JsonSerializer.Deserialize<T>(data);
        }

        /// <summary>
        /// Deep-copy an object by round-tripping it through JSON.
        /// </summary>
        /// <typeparam name="T">Type.</typeparam>
        /// <param name="o">Object.</param>
        /// <returns>Copy, or default if the object is null.</returns>
        public static T CopyObject<T>(object o)
        {
            if (o == null) return default(T);
            string json = SerializeJson(o, false);
            return DeserializeJson<T>(json);
        }

        #endregion

        #region Internal-Helpers

        /// <summary>
        /// Normalize a timestamp to UTC.  Unspecified kinds are assumed to already be UTC.
        /// </summary>
        internal static DateTime ToUtc(DateTime dt)
        {
            if (dt.Kind == DateTimeKind.Utc) return dt;
            if (dt.Kind == DateTimeKind.Local) return dt.ToUniversalTime();
            return DateTime.SpecifyKind(dt, DateTimeKind.Utc);
        }

        /// <summary>
        /// Format a timestamp for persistence.
        /// </summary>
        internal static string FormatDate(DateTime dt)
        {
            return ToUtc(dt).ToString(DateFormat, CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Parse a persisted timestamp as UTC.
        /// </summary>
        internal static DateTime ParseDate(string value)
        {
            if (String.IsNullOrEmpty(value)) throw new ArgumentNullException(nameof(value));

            DateTimeStyles styles = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
            if (DateTime.TryParseExact(value, _DateFormats, CultureInfo.InvariantCulture, styles, out DateTime ret)) return ret;
            return DateTime.Parse(value, CultureInfo.InvariantCulture, styles);
        }

        /// <summary>
        /// Lower-case hexadecimal encoding.
        /// </summary>
        internal static string ToHex(byte[] data)
        {
            if (data == null) return null;
            StringBuilder sb = new StringBuilder(data.Length * 2);
            foreach (byte b in data) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        /// <summary>
        /// Truncate a string to a maximum length.
        /// </summary>
        internal static string Truncate(string value, int maxLength)
        {
            if (value == null || value.Length <= maxLength) return value;
            return value.Substring(0, maxLength);
        }

        #endregion
    }
}
