namespace OmlCodeMode.Runtime;

/// <summary>
/// Reserved paths the guest's <c>step(name, fn)</c> uses over the normal call op. Not policy-gated tools: they only read and
/// write this run's own step records.
/// <list type="bullet">
/// <item><c>$step.get {name}</c> consumes no Seq and writes no log entry. It answers <c>{"done":false}</c>, or
/// <c>{"done":true,"value":..,"state":{..}}</c> when the run recorded that step finished (the host then jumps its Seq past the
/// step's own calls, so the rest of the program lines up with the recording).</item>
/// <item><c>$step.put {name, value, state}</c> takes the next Seq and logs one <c>call</c> entry: Tool <c>$step.put</c>, ArgsJson
/// <c>{"from":firstSeq,"name":..,"state":..}</c> (state omitted when empty), ResultJson the step's value.</item>
/// </list>
/// </summary>
internal static class StepTools
{
    public const string GetPath = "$step.get";
    public const string PutPath = "$step.put";
}
