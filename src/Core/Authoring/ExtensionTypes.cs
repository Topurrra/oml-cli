using E = OutSystems.Model.Extensions;

namespace OmlCli.Core.Authoring;

// A type of an extension by its spec name, for `oml extension` and for the stand-in extensions that references make.
static class ExtensionTypes
{
    internal static E.IType Resolve(E.IExtension extension, string name)
    {
        if (name.StartsWith("List of ", StringComparison.OrdinalIgnoreCase))
            return (E.IType)Reflect.Call(extension, "GetOrCreateListType", Resolve(extension, name[8..]))!;
        var basic =
            typeof(E.IExtension).GetProperties()
                .FirstOrDefault(p => p.Name.Equals(name.Replace(" ", "") + "Type", StringComparison.OrdinalIgnoreCase));
        return basic?.GetValue(extension) as E.IType ?? extension.Structures.SingleOrDefault(s => s.Name == name)
            ?? throw new ModelError($"Unknown extension type '{name}'");
    }
}
