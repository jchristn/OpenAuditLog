namespace OpenAuditLog.Redaction
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text.Json;
    using System.Text.Json.Nodes;

    /// <summary>
    /// Masks the values of named properties, at any depth, in an entry's identity, source, target, resource and metadata
    /// before the entry is persisted.  Use as <see cref="AuditLogOptions.Redactor"/>:
    /// <code>options.Redactor = new PropertyRedactor("password", "ssn", "creditCard").Redact;</code>
    /// </summary>
    public class PropertyRedactor
    {
        #region Public-Members

        /// <summary>
        /// Property names to mask (case-insensitive).
        /// </summary>
        public IReadOnlyCollection<string> PropertyNames
        {
            get { return _PropertyNames.ToList(); }
        }

        /// <summary>
        /// Replacement value.
        /// </summary>
        public string Mask { get; set; } = "***";

        #endregion

        #region Private-Members

        private readonly HashSet<string> _PropertyNames;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="propertyNames">Property names to mask (case-insensitive).</param>
        public PropertyRedactor(params string[] propertyNames)
        {
            if (propertyNames == null || propertyNames.Length < 1) throw new ArgumentException("At least one property name is required.", nameof(propertyNames));
            _PropertyNames = new HashSet<string>(propertyNames.Where(p => !String.IsNullOrEmpty(p)), StringComparer.OrdinalIgnoreCase);
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Redact an entry in place.
        /// </summary>
        /// <param name="entry">Entry.</param>
        /// <returns>The same entry.</returns>
        public AuditLogEntry Redact(AuditLogEntry entry)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));

            entry.Identity = RedactObject(entry.Identity);
            entry.Source = RedactObject(entry.Source);
            entry.Target = RedactObject(entry.Target);
            entry.Resource = RedactObject(entry.Resource);
            entry.Metadata = RedactObject(entry.Metadata);
            return entry;
        }

        /// <summary>
        /// Redact an arbitrary object.  Objects and arrays are returned as JSON DOM nodes; scalars are returned unchanged.
        /// </summary>
        /// <param name="value">Value.</param>
        /// <returns>Redacted value.</returns>
        public object RedactObject(object value)
        {
            if (value == null) return null;
            if (value is string || value.GetType().IsPrimitive || value is decimal || value is DateTime || value is Guid || value is Enum) return value;

            JsonNode node = value as JsonNode ?? JsonSerializer.SerializeToNode(value);
            if (node == null) return null;
            if (value is JsonNode) node = node.DeepClone();

            Walk(node);
            return node;
        }

        #endregion

        #region Private-Methods

        private void Walk(JsonNode node)
        {
            if (node is JsonObject obj)
            {
                foreach (string key in obj.Select(p => p.Key).ToList())
                {
                    if (_PropertyNames.Contains(key))
                    {
                        obj[key] = Mask;
                    }
                    else if (obj[key] != null)
                    {
                        Walk(obj[key]);
                    }
                }
            }
            else if (node is JsonArray array)
            {
                foreach (JsonNode child in array)
                {
                    if (child != null) Walk(child);
                }
            }
        }

        #endregion
    }
}
