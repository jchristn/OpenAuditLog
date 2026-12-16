namespace OpenAuditLog.Formatting
{
    using System;
    using System.Globalization;
    using System.Text;
    using System.Text.Json;
    using System.Text.Json.Nodes;

    /// <summary>
    /// Converts entries into SIEM-friendly formats: ArcSight Common Event Format (CEF) and the Open Cybersecurity Schema Framework (OCSF).
    /// </summary>
    public static class AuditLogFormatters
    {
        #region Public-Members

        /// <summary>
        /// Vendor name written to CEF headers and OCSF metadata.
        /// </summary>
        public const string DefaultVendor = "OpenAuditLog";

        /// <summary>
        /// Product name written to CEF headers and OCSF metadata.
        /// </summary>
        public const string DefaultProduct = "OpenAuditLog";

        /// <summary>
        /// OCSF schema version the mapping targets.
        /// </summary>
        public const string OcsfVersion = "1.3.0";

        #endregion

        #region CEF

        /// <summary>
        /// Format an entry as a CEF:0 line.
        /// </summary>
        /// <param name="entry">Entry.</param>
        /// <param name="vendor">Device vendor.</param>
        /// <param name="product">Device product.</param>
        /// <param name="productVersion">Device version.</param>
        /// <returns>CEF line.</returns>
        public static string ToCef(AuditLogEntry entry, string vendor = DefaultVendor, string product = DefaultProduct, string productVersion = null)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));

            string type = String.IsNullOrEmpty(entry.Type) ? "event" : entry.Type;
            StringBuilder sb = new StringBuilder();
            sb.Append("CEF:0|")
              .Append(EscapeCefHeader(vendor ?? DefaultVendor)).Append('|')
              .Append(EscapeCefHeader(product ?? DefaultProduct)).Append('|')
              .Append(EscapeCefHeader(productVersion ?? Telemetry.AuditLogTelemetry.Version)).Append('|')
              .Append(EscapeCefHeader(type)).Append('|')
              .Append(EscapeCefHeader(type + " " + entry.Result)).Append('|')
              .Append(CefSeverity(entry.Result).ToString(CultureInfo.InvariantCulture)).Append('|');

            bool first = true;
            void Ext(string key, string value)
            {
                if (value == null) return;
                if (!first) sb.Append(' ');
                sb.Append(key).Append('=').Append(EscapeCefExtension(value));
                first = false;
            }

            Ext("rt", ToUnixMs(entry.CreatedUtc).ToString(CultureInfo.InvariantCulture));
            Ext("externalId", entry.GUID);
            Ext("outcome", entry.Result.ToString());
            Ext("suser", Render(entry.Identity));
            if (entry.Source != null) { Ext("cs1Label", "source"); Ext("cs1", Render(entry.Source)); }
            if (entry.Target != null) { Ext("cs2Label", "target"); Ext("cs2", Render(entry.Target)); }
            if (entry.Resource != null) { Ext("cs3Label", "resource"); Ext("cs3", Render(entry.Resource)); }
            if (entry.Metadata != null) { Ext("cs4Label", "metadata"); Ext("cs4", Render(entry.Metadata)); }
            if (entry.ContentLength != 0) Ext("fsize", entry.ContentLength.ToString(CultureInfo.InvariantCulture));
            if (entry.Sequence > 0) { Ext("cn1Label", "sequence"); Ext("cn1", entry.Sequence.ToString(CultureInfo.InvariantCulture)); }
            if (!String.IsNullOrEmpty(entry.Hash)) { Ext("cs5Label", "hash"); Ext("cs5", entry.Hash); }
            if (!String.IsNullOrEmpty(entry.PreviousHash)) { Ext("cs6Label", "previousHash"); Ext("cs6", entry.PreviousHash); }

            return sb.ToString();
        }

        #endregion

        #region OCSF

        /// <summary>
        /// Map an entry to an OCSF API Activity (class 6003) event.  Fields without a direct OCSF equivalent are placed under <c>unmapped</c>.
        /// </summary>
        /// <param name="entry">Entry.</param>
        /// <param name="vendor">Vendor name.</param>
        /// <param name="product">Product name.</param>
        /// <returns>JSON object.</returns>
        public static JsonObject ToOcsf(AuditLogEntry entry, string vendor = DefaultVendor, string product = DefaultProduct)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));

            int statusId;
            switch (entry.Result)
            {
                case EventResult.Success: statusId = 1; break;
                case EventResult.Failure:
                case EventResult.Denied: statusId = 2; break;
                default: statusId = 0; break;
            }

            JsonObject ocsf = new JsonObject
            {
                ["class_uid"] = 6003,
                ["class_name"] = "API Activity",
                ["category_uid"] = 6,
                ["category_name"] = "Application Activity",
                ["activity_id"] = 99,
                ["activity_name"] = String.IsNullOrEmpty(entry.Type) ? "Other" : entry.Type,
                ["type_uid"] = 600399,
                ["time"] = ToUnixMs(entry.CreatedUtc),
                ["severity_id"] = entry.Result == EventResult.Denied || entry.Result == EventResult.Failure ? 3 : 1,
                ["status_id"] = statusId,
                ["status"] = statusId == 1 ? "Success" : statusId == 2 ? "Failure" : "Unknown",
                ["metadata"] = new JsonObject
                {
                    ["version"] = OcsfVersion,
                    ["uid"] = entry.GUID,
                    ["product"] = new JsonObject
                    {
                        ["name"] = product ?? DefaultProduct,
                        ["vendor_name"] = vendor ?? DefaultVendor,
                        ["version"] = Telemetry.AuditLogTelemetry.Version
                    }
                }
            };

            if (entry.Result == EventResult.Denied) ocsf["status_detail"] = "Denied";
            if (entry.Sequence > 0) ((JsonObject)ocsf["metadata"])["sequence"] = entry.Sequence;

            string identity = AsString(entry.Identity);
            if (identity != null) ocsf["actor"] = new JsonObject { ["user"] = new JsonObject { ["name"] = identity } };

            string source = AsString(entry.Source);
            if (source != null) ocsf["src_endpoint"] = new JsonObject { ["name"] = source };

            JsonObject unmapped = new JsonObject();
            AddNode(unmapped, "identity", entry.Identity);
            AddNode(unmapped, "source", entry.Source);
            AddNode(unmapped, "target", entry.Target);
            AddNode(unmapped, "resource", entry.Resource);
            AddNode(unmapped, "metadata", entry.Metadata);
            if (entry.ContentLength != 0) unmapped["content_length"] = entry.ContentLength;
            if (!String.IsNullOrEmpty(entry.Hash)) unmapped["hash"] = entry.Hash;
            if (!String.IsNullOrEmpty(entry.PreviousHash)) unmapped["previous_hash"] = entry.PreviousHash;
            if (unmapped.Count > 0) ocsf["unmapped"] = unmapped;

            return ocsf;
        }

        /// <summary>
        /// Map an entry to OCSF and serialize it as compact JSON.
        /// </summary>
        /// <param name="entry">Entry.</param>
        /// <returns>JSON.</returns>
        public static string ToOcsfJson(AuditLogEntry entry)
        {
            return ToOcsf(entry).ToJsonString();
        }

        #endregion

        #region Internal-Helpers

        internal static long ToUnixMs(DateTime dt)
        {
            return (long)(Common.ToUtc(dt) - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
        }

        /// <summary>
        /// Render a value as text: strings verbatim, everything else as compact JSON.
        /// </summary>
        internal static string Render(object value)
        {
            if (value == null) return null;
            string s = AsString(value);
            return s ?? Common.SerializeJson(value, false);
        }

        #endregion

        #region Private-Methods

        private static string AsString(object value)
        {
            if (value is string s) return s;
            if (value is JsonElement e && e.ValueKind == JsonValueKind.String) return e.GetString();
            if (value is JsonValue v && v.TryGetValue(out string vs)) return vs;
            return null;
        }

        private static void AddNode(JsonObject obj, string key, object value)
        {
            if (value == null) return;
            obj[key] = value is JsonNode node ? node.DeepClone() : JsonSerializer.SerializeToNode(value);
        }

        private static int CefSeverity(EventResult result)
        {
            switch (result)
            {
                case EventResult.Denied: return 7;
                case EventResult.Failure: return 5;
                default: return 3;
            }
        }

        private static string EscapeCefHeader(string value)
        {
            return value.Replace("\\", "\\\\").Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");
        }

        private static string EscapeCefExtension(string value)
        {
            return value.Replace("\\", "\\\\").Replace("=", "\\=").Replace("\r\n", "\\n").Replace("\n", "\\n").Replace("\r", "\\r");
        }

        #endregion
    }
}
