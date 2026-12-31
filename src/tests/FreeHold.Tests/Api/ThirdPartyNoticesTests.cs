using System.Text.Json;

namespace FreeHold.Tests.Api;

[TestClass]
[TestCategory("Integration")]
public sealed class ThirdPartyNoticesTests
{
    // Windows only, under Microsoft's own terms. The image leaves its file out.
    private const string NotShipped = "Microsoft.Data.SqlClient.SNI.runtime";

    [TestMethod]
    public void Notices_NameEveryPackageTheServerIsPublishedWith()
    {
        var notices = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.txt"));
        using var dependencies = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "FreeHold.Api.deps.json")));

        var missing = dependencies.RootElement.GetProperty("libraries").EnumerateObject()
            .Where(library => library.Value.GetProperty("type").GetString() == "package")
            .Select(library => library.Name.Split('/')[0])
            .Where(name => name != NotShipped && !notices.Contains($"\n{name} ", StringComparison.Ordinal))
            .ToList();

        Assert.IsEmpty(missing, $"Add to src/THIRD-PARTY-NOTICES.txt: {string.Join(", ", missing)}");
    }
}
