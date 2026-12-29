using Mars.UI.Services;
using Xunit;

namespace Mars.Tests;

public class LocalizationTests
{
    [Fact]
    public void KeepsEnglishAvailableWhenThePackagedLanguageFileIsInvalid()
    {
        var directory = Directory.CreateTempSubdirectory("mars-localization-");
        try
        {
            var paths = new TestPaths(directory.FullName);
            Directory.CreateDirectory(paths.LanguagesDirectory);
            File.WriteAllText(Path.Combine(paths.LanguagesDirectory, "en-US.json"), "{ invalid JSON");

            var localization = new LocalizationService(paths);

            Assert.Equal("en-US", Assert.Single(localization.GetAvailableLanguages()).Code);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed record TestPaths(string AppDirectory) : IPathsService
    {
        public string ConfigDirectory => AppDirectory;
        public string AssetsDirectory => Path.Combine(AppDirectory, "Assets");
        public string LanguagesDirectory => Path.Combine(AssetsDirectory, "Languages");
    }
}
