using BiliIndexTranslate.Core.Settings;
using Xunit;

namespace BiliIndexTranslate.Core.Tests;

/// <summary>
/// Regression coverage for the S1 stability fix in <see cref="SettingsStore"/>:
/// a non-integer "schemaVersion" used to throw (InvalidOperationException/FormatException) out of
/// Load() instead of degrading to defaults, and a failed Save() could leave a stale .tmp behind.
/// </summary>
public class SettingsStoreSchemaVersionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bit-tests-" + Guid.NewGuid().ToString("N"));
    private string File_ => Path.Combine(_dir, "settings.json");
    private string Bad_ => File_ + ".bad";
    private string Tmp_ => File_ + ".tmp";

    public SettingsStoreSchemaVersionTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
        GC.SuppressFinalize(this);
    }

    private SettingsStore NewStore() => new(File_, new ReversibleProtector());

    [Fact]
    public void StringSchemaVersion_IsTreatedAsMalformed_BackedUp_AndDefaultsRestored()
    {
        File.WriteAllText(File_, """{ "schemaVersion": "2", "targetLanguage": "ja", "model": "some-other-model" }""");

        var r = NewStore().Load();

        Assert.True(r.WasMalformed);
        Assert.False(r.WasMigrated);
        Assert.Equal(AppSettings.CurrentSchemaVersion, r.Settings.SchemaVersion);
        Assert.Equal("zh-Hans", r.Settings.TargetLanguage);
        Assert.Equal(AppSettings.DefaultModel, r.Settings.Model);
        Assert.Equal(AppSettings.DefaultApiKey, r.Settings.ApiKey);
        Assert.Contains("schemaVersion", r.Note);
        Assert.Contains(".bad", r.Note);
    }

    [Fact]
    public void StringSchemaVersion_WritesBadBackupOfTheOriginalBytes()
    {
        var original = """{ "schemaVersion": "2", "model": "some-other-model" }""";
        File.WriteAllText(File_, original);

        NewStore().Load();

        Assert.True(File.Exists(Bad_));
        Assert.Equal(original, File.ReadAllText(Bad_));
        Assert.True(File.Exists(File_)); // source is kept, not moved
    }

    [Theory]
    [InlineData("""{ "schemaVersion": 2.5 }""")]
    [InlineData("""{ "schemaVersion": {} }""")]
    [InlineData("""{ "schemaVersion": [] }""")]
    [InlineData("""{ "schemaVersion": null }""")]
    [InlineData("""{ "schemaVersion": true }""")]
    public void NonIntegerSchemaVersion_RecoversDefaults_ViaBackupMalformed_WithoutThrowing(string json)
    {
        File.WriteAllText(File_, json);

        var r = NewStore().Load();

        Assert.True(r.WasMalformed);
        Assert.Equal(AppSettings.CurrentSchemaVersion, r.Settings.SchemaVersion);
        Assert.Equal(AppSettings.DefaultBaseUrl, r.Settings.BaseUrl);
        Assert.True(File.Exists(Bad_));
        Assert.Equal(json, File.ReadAllText(Bad_));
    }

    [Fact]
    public void ValidIntegerSchemaVersion_LoadsNormally_AndCreatesNoBadFile()
    {
        File.WriteAllText(File_, """{ "schemaVersion": 2, "model": "gpt-4o", "textScale": 1.2 }""");

        var r = NewStore().Load();

        Assert.False(r.WasMalformed);
        Assert.False(r.WasMigrated);
        Assert.Null(r.Note);
        Assert.Equal("gpt-4o", r.Settings.Model);
        Assert.Equal(1.2, r.Settings.TextScale);
        Assert.Equal(AppSettings.CurrentSchemaVersion, r.Settings.SchemaVersion);
        Assert.False(File.Exists(Bad_));
        Assert.False(File.Exists(Tmp_));
    }

    [Fact]
    public void ValidIntegerSchemaVersion_1_StillMigrates_WithoutTouchingBadFile()
    {
        File.WriteAllText(File_, """{ "schemaVersion": 1, "apiKey": "old-plain-key" }""");

        var r = NewStore().Load();

        Assert.False(r.WasMalformed);
        Assert.True(r.WasMigrated);
        Assert.Equal("old-plain-key", r.Settings.ApiKey);
        Assert.False(File.Exists(Bad_));
    }

    [Fact]
    public void Save_LeavesNoTmpFile_AndRoundTripsCleanly()
    {
        var store = NewStore();
        var saved = new AppSettings { Model = "Index-Translate-2B", ApiKey = "sk-secret", UseRelay = true, TextScale = 1.3 };

        store.Save(saved);

        Assert.True(File.Exists(File_));
        Assert.False(File.Exists(Tmp_));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));

        var r = store.Load();
        Assert.False(r.WasMalformed);
        Assert.False(r.WasMigrated);
        Assert.Equal("Index-Translate-2B", r.Settings.Model);
        Assert.Equal("sk-secret", r.Settings.ApiKey);
        Assert.True(r.Settings.UseRelay);
        Assert.Equal(1.3, r.Settings.TextScale);
        Assert.Equal(AppSettings.CurrentSchemaVersion, r.Settings.SchemaVersion);
    }

    [Fact]
    public void Save_OverwritesExistingFile_LeavingNoTmpFile()
    {
        var store = NewStore();
        store.Save(new AppSettings { Model = "first-model" });
        Assert.False(File.Exists(Tmp_));

        store.Save(new AppSettings { Model = "second-model" });

        Assert.False(File.Exists(Tmp_));
        Assert.Equal("second-model", store.Load().Settings.Model);
        Assert.Single(Directory.GetFiles(_dir));
    }
}
