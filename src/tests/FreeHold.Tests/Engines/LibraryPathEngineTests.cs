using System.Text;
using FreeHold.Core.Engines;

namespace FreeHold.Tests.Engines;

[TestClass]
[TestCategory("Unit")]
public sealed class LibraryPathEngineTests
{
    private readonly LibraryPathEngine _engine = new();

    [TestMethod]
    public void Place_WithADate_UsesTheMonthWhereItWasTaken()
    {
        // Already the next month in UTC.
        var takenAt = new DateTimeOffset(2026, 12, 31, 23, 0, 0, TimeSpan.FromHours(-5));

        Assert.AreEqual(new LibraryPlace("7/2026/12", "IMG_1.HEIC"), _engine.Place(7, takenAt, "IMG_1.HEIC"));
    }

    [TestMethod]
    public void Place_WithoutADate_IsUndated()
    {
        Assert.AreEqual("7/Undated", _engine.Place(7, null, "a.jpg").Folder);
    }

    [TestMethod]
    [DataRow("../../etc/passwd", "_.._etc_passwd")]
    [DataRow("a\\b:c*d?e\"f<g>h|i.jpg", "a_b_c_d_e_f_g_h_i.jpg")]
    [DataRow("a\tb.jpg", "a_b.jpg")]
    [DataRow(".hidden", "hidden")]
    [DataRow("name. ", "name")]
    [DataRow("..", "file")]
    [DataRow("con.jpg", "_con.jpg")]
    [DataRow("LPT1", "_LPT1")]
    [DataRow("console.jpg", "console.jpg")]
    [DataRow("Zoë's vidéo 🎬.mov", "Zoë's vidéo 🎬.mov")]
    public void Place_AnyName_IsSafeOnEveryFileSystem(string name, string expected)
    {
        Assert.AreEqual(expected, _engine.Place(1, null, name).FileName);
    }

    [TestMethod]
    [DataRow("a", ".jpg", ".jpg")]
    [DataRow("é", ".jpg", ".jpg")]
    [DataRow("🎬", ".mov", ".mov")]
    [DataRow("a", ".an-extension-that-is-too-long-to-keep", "")]
    public void Place_LongName_IsShortenedAndKeepsAShortExtension(string repeated, string extension, string kept)
    {
        var name = string.Concat(Enumerable.Repeat(repeated, 400)) + extension;

        var safe = _engine.Place(1, null, name).FileName;

        Assert.IsLessThanOrEqualTo(200, Encoding.UTF8.GetByteCount(safe));
        Assert.IsGreaterThan(190, Encoding.UTF8.GetByteCount(safe));
        Assert.EndsWith(kept, safe);
        Assert.DoesNotContain("\uFFFD", safe);
    }

    [TestMethod]
    public void Place_WithAChosenFolder_UsesItWhateverTheDate()
    {
        var takenAt = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

        Assert.AreEqual(
            new LibraryPlace("7/Family/Scans", "a.jpg", true), _engine.Place(7, takenAt, "a.jpg", "Family/Scans"));
    }

    [TestMethod]
    [DataRow("2026", "03", "_03")]
    [DataRow("2026", "12", "_12")]
    [DataRow("2026", "13", "13")]
    [DataRow("2026", "3", "3")]
    [DataRow("Scans", "03", "03")]
    public void Place_NamedLikeAMonthInAYearsFolder_LeavesTheMonthFree(string folder, string name, string expected)
    {
        Assert.AreEqual(expected, _engine.Place(7, null, name, folder).FileName);
    }

    [TestMethod]
    [DataRow("Family")]
    [DataRow("Family/Scans")]
    [DataRow("2026/12")]
    [DataRow("Undated")]
    [DataRow("incoming")]
    [DataRow("Zoë's 🎬 100% [a]_b!")]
    [DataRow("a/b/c/d/e/f/g/h/i/j")]
    public void ReadFolder_UsableFolder_IsKeptAsItIs(string folder)
    {
        Assert.AreEqual(folder, _engine.ReadFolder(folder));
    }

    [TestMethod]
    public void ReadFolder_DecomposedName_IsComposed()
    {
        Assert.AreEqual("Zo\u00EB", _engine.ReadFolder("Zoe\u0308"));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("/a")]
    [DataRow("a/")]
    [DataRow("a//b")]
    [DataRow(".")]
    [DataRow("..")]
    [DataRow("a/../b")]
    [DataRow("../a")]
    [DataRow(".hidden")]
    [DataRow("a.")]
    [DataRow(" a")]
    [DataRow("a ")]
    [DataRow("a\\b")]
    [DataRow("C:")]
    [DataRow("a*")]
    [DataRow("a?")]
    [DataRow("a|b")]
    [DataRow("a\"b")]
    [DataRow("a<b>")]
    [DataRow("a\u0000b")]
    [DataRow("a\nb")]
    [DataRow("CON")]
    [DataRow("a/nul.txt")]
    [DataRow("a/b/c/d/e/f/g/h/i/j/k")]
    public void ReadFolder_UnusableFolder_IsRefused(string folder)
    {
        Assert.IsNull(_engine.ReadFolder(folder));
    }

    // Built here: a test's data cannot carry half a surrogate pair.
    [TestMethod]
    public void ReadFolder_HalfACharacter_IsRefused()
    {
        Assert.IsNull(_engine.ReadFolder("a" + '\uD800'));
        Assert.IsNull(_engine.ReadFolder('\uDC00' + "a"));
    }

    [TestMethod]
    public void ReadFolder_TooLong_IsRefused()
    {
        var part = new string('a', 100);

        Assert.IsNull(_engine.ReadFolder(new string('a', 201)));
        Assert.IsNull(_engine.ReadFolder(string.Join('/', Enumerable.Repeat(part, 5))));
        Assert.IsNull(_engine.ReadFolder(new string('a', 5000)));
        Assert.IsNotNull(_engine.ReadFolder(string.Join('/', part, part, part, part, new string('a', 96))));
    }

    [TestMethod]
    [DataRow("7/a.jpg", "")]
    [DataRow("7/Undated/a.jpg", "Undated")]
    [DataRow("7/a/b/c.jpg", "a/b")]
    public void FolderOf_LibraryPath_LeavesOutTheUserAndTheName(string path, string expected)
    {
        Assert.AreEqual(expected, _engine.FolderOf(path));
    }

    [TestMethod]
    [DataRow("7/2003/01/a.jpg", "2003-01-31T23:30:00-05:00", null)]
    [DataRow("7/Undated/a.jpg", null, null)]
    [DataRow("7/undated/a.jpg", null, null)]
    [DataRow("content/a1b2", null, null)]
    [DataRow("7/2003/02/a.jpg", "2003-01-31T23:30:00-05:00", "2003/02")]
    [DataRow("7/Family/Scans/a.jpg", "2003-01-31T23:30:00-05:00", "Family/Scans")]
    [DataRow("7/2003/01/a.jpg", null, "2003/01")]
    public void ChosenFolder_OnlyTheUsersOwn_IsGiven(string path, string? takenAt, string? expected) =>
        Assert.AreEqual(
            expected,
            _engine.ChosenFolder(
                path,
                takenAt is null ? null : DateTimeOffset.Parse(takenAt, System.Globalization.CultureInfo.InvariantCulture)));
}
