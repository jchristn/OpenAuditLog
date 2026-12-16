# Test.Automated

Touchstone console runner for OpenAuditLog. It executes the shared test descriptors defined in
`Test.Shared` (`OpenAuditLogSuites.All`) and prints a readable pass/fail summary without requiring
`dotnet test`. The process exit code is zero only when every executed test passes.

## Run

```
dotnet run --project src/Test.Automated/Test.Automated.csproj -f net10.0
```

## Filter

```
dotnet run --project src/Test.Automated/Test.Automated.csproj -f net10.0 -- --suite emitter
dotnet run --project src/Test.Automated/Test.Automated.csproj -f net10.0 -- --test round_trip
```

- `--suite <text>` runs only suites whose id contains `<text>` (case-insensitive).
- `--test <text>` runs only tests whose id contains `<text>` (case-insensitive).
- `--help` shows usage.

The same descriptors are also hosted by `Test.Xunit` (xUnit v3) and `Test.Nunit` (NUnit), which report each case as an individual test, so they can be
run through `dotnet test` and standard CI tooling.
