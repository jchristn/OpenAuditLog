namespace Test.Shared
{
    using System.Collections.Generic;
    using Touchstone.Core;

    /// <summary>
    /// Supplies the shared suites to hosts that rebuild cases by type, such as the xUnit v3 adapter.
    /// </summary>
    public sealed class OpenAuditLogSuiteProvider : ITestSuiteProvider
    {
        /// <inheritdoc />
        public IReadOnlyList<TestSuiteDescriptor> Suites
        {
            get { return OpenAuditLogSuites.All; }
        }
    }
}
