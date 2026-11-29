using Seg;

namespace Segusum.Tests;

public class RoomGraphicsPathTests
{
    [Fact]
    public void ExplicitWebRootUsesCurrentSourceEvenWhenBuildCopyExists()
    {
        string temp = Path.Combine(Path.GetTempPath(), "segusum-graphics-" + Guid.NewGuid().ToString("N"));
        string source = Path.Combine(temp, "project", "wwwroot");
        string build = Path.Combine(temp, "build", "wwwroot");
        string relative = Path.Combine("img", "room-assets", "layer_data.json");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(source, relative))!);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(build, relative))!);
            File.WriteAllText(Path.Combine(source, relative), "new");
            File.WriteAllText(Path.Combine(build, relative), "old");

            string resolved = Utils.ResolveRoomGraphicsPath("~/img/room-assets/layer_data.json", source);
            Assert.Equal(Path.Combine(source, relative), resolved);
            Assert.Equal("new", File.ReadAllText(resolved));
            File.WriteAllText(resolved, "edited while server runs");
            Assert.Equal("edited while server runs", File.ReadAllText(
                Utils.ResolveRoomGraphicsPath("~/img/room-assets/layer_data.json", source)));

            File.Delete(resolved);
            Assert.Equal(resolved, Utils.ResolveRoomGraphicsPath("~/img/room-assets/layer_data.json", source));
            Assert.False(File.Exists(resolved));
            Assert.True(File.Exists(Path.Combine(build, relative)));
        }
        finally
        {
            Directory.Delete(temp, true);
        }
    }

    [Fact]
    public void ExplicitWebRootRejectsPathOutsideRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "segusum-source-webroot");
        Assert.Throws<InvalidDataException>(() =>
            Utils.ResolveRoomGraphicsPath("~/../layer_data.json", root));
    }
}
