namespace PerfLab.Api;

/// <summary>
/// Namespaced marker used by PerfLab.LoadTests as the <c>TEntryPoint</c> for
/// <c>WebApplicationFactory</c>. Avoids the global-namespace <c>Program</c> clash
/// between the API's top-level statements and the test project's own top-level <c>Program</c>.
/// </summary>
public sealed class ApiMarker;
