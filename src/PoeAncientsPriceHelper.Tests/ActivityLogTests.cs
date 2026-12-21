using PoeAncientsPriceHelper;

namespace PoeAncientsPriceHelper.Tests;

public class ActivityLogTests
{
    [Fact]
    public void AppendsOneLinePerEvent()
    {
        using var dir = new TempDir();
        AppPaths.LogActivity("scan paused: calibrating", dir.Path);
        AppPaths.LogActivity("scan resumed", dir.Path);
        var lines = File.ReadAllLines(Path.Combine(dir.Path, "activity.log"));
        Assert.Equal(2, lines.Length);
        Assert.EndsWith("scan resumed", lines[1]);
    }

    [Fact]
    public void StartsAFreshFile_WhenFull_KeepingThePreviousOne()
    {
        using var dir = new TempDir();
        var log = Path.Combine(dir.Path, "activity.log");
        File.WriteAllText(log, new string('x', 300 * 1024));
        AppPaths.LogActivity("scan resumed", dir.Path);
        Assert.Single(File.ReadAllLines(log));
        Assert.True(File.Exists(Path.Combine(dir.Path, "activity.old.log")));
    }
}
