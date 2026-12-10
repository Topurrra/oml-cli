namespace OmlCli.Tests;

// Tests that change process-wide state (environment variables, Console.Out, statics such as ProjectConfig.PersonInSelfTest)
// join this collection: xUnit runs the members of one collection one after the other, and never beside another collection.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessStateCollection
{
    public const string Name = "ProcessState";
}
