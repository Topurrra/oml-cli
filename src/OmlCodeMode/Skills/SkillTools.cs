namespace OmlCodeMode.Skills;

/// <summary>
/// Reserved pseudo tool paths the guest helpers skills() and use_skill() send over the ordinary call op.
/// The '$' keeps them out of every connector namespace. Both are read-only: the guest can list and load, never write.
/// </summary>
public static class SkillTools
{
    public const string ListPath = "$skills.list";
    public const string LoadPath = "$skills.load";
}
