using System.IO.Compression;
using System.Text;
using OmlCli.Core.Models;
using OmlCli.Core.Packaging;
using OmlCli.Shared;

namespace OmlCli.Tests.Core;

// The pieces that need no model: the expression parser, the module header reader and the package manifest reader.
// They only touch temp files and the module zip.
public class NewParsersTests
{
    // Valid expressions parse and canonicalize keyword casing and spacing.
    [Theory]
    [InlineData("A + B", "A + B")]
    [InlineData("A+B", "A + B")]
    [InlineData("NOT A AND B", "not A and B")]
    [InlineData("GetOrders.List.Current.Order.Total", "GetOrders.List.Current.Order.Total")]
    [InlineData("Order.Id = OrderId", "Order.Id = OrderId")]
    [InlineData("Count >= 0 AND Count <= 10", "Count >= 0 and Count <= 10")]
    [InlineData("Name like \"A%\"", "Name like \"A%\"")]
    [InlineData("x[1] + x[2]", "x[1] + x[2]")]
    [InlineData("f(1, x: 2)", "f(1, x: 2)")]
    [InlineData("#2026-10-5#", "#2026-10-5#")]
    [InlineData("#10:30#", "#10:30#")]
    [InlineData("#2026-10-5 10:30:0#", "#2026-10-5 10:30:0#")]
    [InlineData("{Name: \"a\", Count: 1}", "{Name: \"a\", Count: 1}")]
    [InlineData("[1, 2, 3]", "[1, 2, 3]")]
    [InlineData("NullIdentifier()", "NullIdentifier()")]
    [InlineData("-Amount", "-Amount")]
    [InlineData("EncodeHtml(Name)", "EncodeHtml(Name)")]
    public void Expression_parses_and_is_canonicalized(string input, string expected)
    {
        var result = Expressions.TryParse(input);
        Assert.True(result.Ok, $"expr parse failed: {input}: {result.Error}");
        Assert.True(result.Text == expected, $"expr canonical mismatch: '{input}' -> '{result.Text}', expected '{expected}'");
    }

    // Invalid expressions report an error with the parser vocabulary.
    [Theory]
    [InlineData("A +")]
    [InlineData("f(")]
    [InlineData("Name =")]
    [InlineData("\"unterminated")]
    [InlineData("#2026-13-1#")]
    [InlineData("A B")]
    [InlineData("(")]
    [InlineData("x[")]
    [InlineData("like")]
    public void Invalid_expression_is_refused(string input)
    {
        var result = Expressions.TryParse(input);
        Assert.False(result.Ok, $"expr accepted invalid: {input} -> '{result.Text}'");
    }

    static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "oml-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void Header_of_a_synthetic_module_is_read()
    {
        var dir = TempDir();
        try
        {
            var fields = new[]
            {
                "11.0.415.100", "11.55.91.65258", "155", "aaaaaaaaaaaaaaaaaaaaaaaaaa", "", "True",
                "HeaderTest", "a module", "2026-10-11 09:00:00", "AAAAAAAAAAAAAAAAAAAAAAAAAA", "", "",
                "AAAAAAAAAAAAAAAAAAAAAAAAAA", "13", "False", "Signaturely", "98", "someone", "", "",
                "False", "", "", "False", "", "", "", "", "", "", "", "CrossDevice", "False", "", "11.0.415.100",
            };
            var header = string.Join("|", fields);
            var bytes = new List<byte> { 79, 77, 76 };
            var utf8 = Encoding.UTF8.GetBytes(header);
            bytes.AddRange(BitConverter.GetBytes(utf8.Length));
            bytes.AddRange(utf8);
            var path = Path.Combine(dir, "header.oml");
            File.WriteAllBytes(path, bytes.ToArray());

            var failures = new Failures();
            var info = ModuleHeader.Read(path);
            Assert.True(info is not null, "header read returned null for a synthetic module");
            failures.Check(info.Name == "HeaderTest" && info.Version == "11.55.91.65258", "header name/version mismatch");
            failures.Check(info.LastUpgradeVersion == "11.0.415.100", "header lastUpgradeVersion mismatch");
            failures.Check(info.ESpaceType == "CrossDevice", "header eSpaceType mismatch");
            failures.Check(info.ContentHash == "", "header contentHash mismatch");
            failures.Check(info.Key == "aaaaaaaaaaaaaaaaaaaaaaaaaa", "header key mismatch");
            failures.Check(info.HasLuvUpgrade, "header hasLuvUpgrade should be true (lastUpgrade < version)");
            var guid = Guid.NewGuid();
            var b64 = Convert.ToBase64String(guid.ToByteArray()).Replace('/', '_').Replace("=", "");
            failures.Check(ModuleHeader.NormalizeKey(b64) == ModuleHeader.NormalizeKey(guid.ToString()), "key normalization across formats failed");
            failures.Check(ModuleHeader.Read(Path.Combine(dir, "nonexistent.oml")) is null, "header read of a missing file did not return null");
            failures.Done();
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public void Manifest_of_a_synthetic_package_is_read()
    {
        var dir = TempDir();
        try
        {
            const string manifest = """
                <?xml version="1.0" encoding="utf-8"?>
                <Pack Schema="3" HubServerVersion="11.55.91" LastUpgradeVersion="11.0.415.100" IsApplicationPack="True" UID="aaaa" Creation="2026-10-11 09:00:00">
                  <Solutions>
                    <Solution UID="bbbb" Name="S" Description="D" ActivationCode="" IsTransient="False" Schema="3">
                      <References/>
                      <Applications>
                        <Application UID="cccc" Name="App" Description="" FrontOfficeEspaceName="App" ForgeBaseVersion="1.0" APIHash="" ContentHash="" ApplicationKind="WebResponsive">
                          <Modules>
                            <Module UID="dddd" Kind="eSpace" Name="App" ESpaceType="CrossDevice"><Signature/></Module>
                          </Modules>
                          <References>
                            <ReferencedApplication UID="eeee" Name="Producer" ForgeBaseVersion="1.0" ApplicationKind="WebResponsive" HasLocalChanges="False">
                              <ReferencedModules>
                                <Module UID="ffff" Kind="eSpace" ESpaceType="WebResponsive">
                                  <ReferencedAPI>
                                    <PublicElement UID="1111" Kind="Action" Name="Ping" CompatibilitySignatureHash="hash1" FullSignatureHash="hash2"/>
                                  </ReferencedAPI>
                                </Module>
                              </ReferencedModules>
                            </ReferencedApplication>
                          </References>
                        </Application>
                      </Applications>
                      <Version UID="gggg" Name="V" Creation="2026-10-11 09:00:00"><References/></Version>
                    </Solution>
                  </Solutions>
                </Pack>
                """;
            var path = Path.Combine(dir, "sample.oap");
            using (var fs = File.Create(path))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                var e = zip.CreateEntry("Manifest.xml");
                using var w = new StreamWriter(e.Open(), Encoding.UTF8);
                w.Write(manifest);
            }

            var pack = PackageManifest.Read(path);
            Assert.True(pack is not null, "manifest read returned null for a synthetic package");
            Assert.True(pack.Schema == 3 && pack.IsApplicationPack, "manifest root attributes mismatch");
            var app = pack.Apps.SingleOrDefault();
            Assert.True(app is not null, "manifest applications missing");
            Assert.True(app.Name == "App" && app.Modules.Count == 1 && app.Modules[0].Name == "App", "manifest application/module mismatch");
            var dep = app.Dependencies.SingleOrDefault();
            Assert.True(dep is not null, "manifest dependency missing");
            Assert.True(dep.Name == "Producer" && dep.Modules.Count == 1 && dep.Modules[0].Api.Count == 1, "manifest dependency modules/elements mismatch");
            var pe = dep.Modules[0].Api[0];
            Assert.True(pe.Name == "Ping" && pe.CompatibilitySignatureHash == "hash1", "manifest public element mismatch");
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }
}
