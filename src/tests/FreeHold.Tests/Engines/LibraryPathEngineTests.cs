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
}
