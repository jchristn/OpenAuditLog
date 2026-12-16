namespace Test.Nunit
{
    using System.Collections.Generic;
    using System.Threading.Tasks;
    using NUnit.Framework;
    using Test.Shared;
    using Touchstone.Core;
    using Touchstone.NunitAdapter;

    /// <summary>
    /// NUnit host for the shared OpenAuditLog Touchstone suites.  Each shared case is reported as its own test.
    /// </summary>
    [TestFixture]
    public sealed class OpenAuditLogTouchstoneTests
    {
        /// <summary>
        /// One NUnit test per shared case.
        /// </summary>
        /// <returns>Test cases.</returns>
        public static IEnumerable<TestCaseData> Cases()
        {
            return TouchstoneNunitCases.From(OpenAuditLogSuites.All);
        }

        /// <summary>
        /// Run one shared case.
        /// </summary>
        /// <param name="testCase">Case.</param>
        /// <returns>Task.</returns>
        [TestCaseSource(nameof(Cases))]
        public Task Run(TestCaseDescriptor testCase)
        {
            return TouchstoneNunit.ExecuteAsync(testCase, null, null, TestContext.CurrentContext.CancellationToken);
        }
    }
}
