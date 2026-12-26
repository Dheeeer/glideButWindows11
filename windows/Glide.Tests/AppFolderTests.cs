using Glide.Core;

namespace Glide.Tests;

public sealed class AppFolderTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("wlide-test").FullName;
    public void Dispose() => Directory.Delete(root, true);
    private string In(params string[] p) => Path.Combine([root, .. p]);

    [Test] public void TakesOverTheGlideFolder()
    {
        Directory.CreateDirectory(In("Glide", "Models"));
        File.WriteAllText(In("Glide", "settings.json"), "old");
        File.WriteAllText(In("Glide", "Models", "m.bin"), "model");
        Check.Equal(In("Wlide"), AppFolder.Find(root));
        Check.Equal("old", File.ReadAllText(In("Wlide", "settings.json")));
        Check.True(File.Exists(In("Wlide", "Models", "m.bin")));
        Check.False(Directory.Exists(In("Glide")));
    }

    [Test] public void NeverOverwritesNewSettings()
    {
        Directory.CreateDirectory(In("Glide"));
        Directory.CreateDirectory(In("Wlide"));
        File.WriteAllText(In("Glide", "settings.json"), "old");
        AppFolder.Find(root);
        Check.Equal("old", File.ReadAllText(In("Wlide", "settings.json")));
        File.WriteAllText(In("Wlide", "settings.json"), "new");
        AppFolder.Find(root);
        Check.Equal("new", File.ReadAllText(In("Wlide", "settings.json")));
    }
}
