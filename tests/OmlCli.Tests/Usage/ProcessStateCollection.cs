namespace OmlCli.Tests.Usage;

// ProjectConfig reads and writes process-wide state (DefaultsOnly, PersonInSelfTest, StartedIn, McpServer.Active, the current
// folder): every test that touches it runs in this collection, one at a time, and puts the state back.
[CollectionDefinition("ProjectConfigState", DisableParallelization = true)]
public sealed class ProjectConfigStateCollection;
