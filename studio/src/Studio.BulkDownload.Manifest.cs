using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace ServiceStudioBridge;

internal static partial class Studio
{
    /// <summary>The manifest as it is on disk. An unreadable one is reported, not silently ignored.</summary>
    private static Manifest ReadManifest(string path)
    {
        var manifest = new Manifest();
        if (!File.Exists(path))
        {
            return manifest;
        }

        try
        {
            var node =
                JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new BridgeException("not a JSON object");
            manifest.Host = node["environment"]?.GetValue<string>();
            foreach (var (application, folder) in node["applications"] as JsonObject ?? new JsonObject())
            {
                if (folder?.GetValue<string>() is { Length: > 0 } name)
                {
                    manifest.Folders[application] = name;
                }
            }

            foreach (var (key, value) in node["modules"] as JsonObject ?? new JsonObject())
            {
                if (value is not JsonObject entry)
                {
                    continue;
                }

                var extra = (JsonObject)entry.DeepClone();
                string Text(string field)
                {
                    var text = extra[field]?.GetValue<string>() ?? string.Empty;
                    extra.Remove(field);
                    return text;
                }

                long Number(string field)
                {
                    var number = extra[field]?.GetValue<long>() ?? 0;
                    extra.Remove(field);
                    return number;
                }

                extra.Remove("key");
                var published = extra["published"]?.GetValue<bool>() ?? false;
                extra.Remove("published");
                var pulledAt =
                    extra["pulledAt"]?.GetValue<string>() is { } at
                    && DateTime.TryParse(
                        at,
                        CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.RoundtripKind,
                        out var when) ? when : default;
                extra.Remove("pulledAt");
                var latestSeen = extra["latestSeen"] is { } seen ? (int?)seen.GetValue<long>() : null;
                extra.Remove("latestSeen");
                manifest.Entries[key] = new ManifestEntry
                {
                    Name = Text("name"),
                    Application = Text("application"),
                    Mode = Text("mode"),
                    Version = (int)Number("version"),
                    VersionId = (int)Number("versionId"),
                    LatestSeen = latestSeen,
                    File = Text("file"),
                    Bytes = Number("bytes"),
                    Sha256 = Text("sha256"),
                    Published = published,
                    PulledAt = pulledAt,
                    Extra = extra,
                };
            }
        }
        catch (Exception ex)
        {
            throw new BridgeException(
                $"Can't read the manifest at {path} ({Reflect.Unwrap(ex).Message}): move it aside, or pass another outputDir. "
                + "Without it every module downloads again.");
        }

        return manifest;
    }

    private static void WriteManifest(string path, Manifest manifest)
    {
        var applications = new JsonObject();
        lock (manifest.Folders)
        {
            foreach (var (application, folder) in manifest.Folders.OrderBy(
                p => p.Key, StringComparer.OrdinalIgnoreCase))
            {
                applications[application] = folder;
            }
        }

        var modules = new JsonObject();
        foreach (var (key, entry) in manifest.Entries.OrderBy(e => e.Value.File, StringComparer.OrdinalIgnoreCase))
        {
            var row = new JsonObject
            {
                ["name"] = entry.Name,
                ["key"] = key,
                ["application"] = entry.Application,
                ["file"] = entry.File,
                ["mode"] = entry.Mode,
                ["version"] = entry.Version,
                ["versionId"] = entry.VersionId,
                ["latestSeen"] = entry.LatestSeen,
                ["published"] = entry.Published,
                ["bytes"] = entry.Bytes,
                ["sha256"] = entry.Sha256,
                ["pulledAt"] = entry.PulledAt.ToString("o"),
            };
            foreach (var (field, value) in entry.Extra)
            {
                row[field] ??= value?.DeepClone();
            }

            modules[key] = row;
        }

        var node = new JsonObject
        {
            ["schema"] = 1,
            ["environment"] = manifest.Host,
            ["applications"] = applications,
            ["modules"] = modules,
        };
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".part";
        File.WriteAllText(temporary, Json.Write(node));
        File.Move(temporary, path, overwrite: true);
    }
}
