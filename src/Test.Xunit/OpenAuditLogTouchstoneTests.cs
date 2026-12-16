namespace Test.Xunit
{
    using System.Threading.Tasks;
    using Test.Shared;
    using Touchstone.Xunit3Adapter;
    using global::Xunit;

    /// <summary>
    /// xUnit v3 host for the shared OpenAuditLog Touchstone suites.  Each shared case is reported as its own test.
    /// </summary>
    public sealed class OpenAuditLogTouchstoneTests
    {
        /// <summary>
        /// One theory row per shared case.
        /// </summary>
        /// <returns>Theory data.</returns>
        public static TheoryData<TouchstoneXunit3Case> Cases()
        {
            return TouchstoneXunit3Cases.From<OpenAuditLogSuiteProvider>();
        }

        /// <summary>
        /// Run one shared case.
        /// </summary>
        /// <param name="testCase">Case.</param>
        /// <returns>Task.</returns>
        [Theory]
        [MemberData(nameof(Cases))]
        public Task Run(TouchstoneXunit3Case testCase)
        {
            return TouchstoneXunit3.ExecuteAsync(testCase, TestContext.Current.CancellationToken);
        }
    }
}
