using System.Text;
using System.Text.Json;
using DeskMate.App.ViewModels;
using DeskMate.Core.Interfaces;
using DeskMate.Core.Models;
using DeskMate.Core.Services;
using DeskMate.Interop;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeskMate.Tests.Services;

/// <summary>配置安全与导入导出完整性测试：DPAPI 加密、导出脱敏、导入不丢字段。</summary>
public sealed class ConfigSecurityAndTransferTests : IDisposable
{
    private readonly string _tempDir;

    public ConfigSecurityAndTransferTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"DeskMate.Tests.{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void SecretProtector_RoundTripsPlaintext_AndAcceptsLegacyPlaintext()
    {
        const string key = "sk-live-secret-12345";
        var cipher = SecretProtector.Protect(key);

        Assert.StartsWith(SecretProtector.Prefix, cipher, StringComparison.Ordinal);
        Assert.NotEqual(key, cipher);
        Assert.Equal(key, SecretProtector.Unprotect(cipher));
        Assert.Equal(key, SecretProtector.Unprotect(key));
        Assert.Equal(string.Empty, SecretProtector.Unprotect("dpapi:not-valid-base64!!!"));
    }

    [Fact]
    public async Task ConfigService_EncryptsApiKeyOnDisk_AndDecryptsOnLoad()
    {
        var path = Path.Combine(_tempDir, "config.json");
        var service = new ConfigService(NullLogger<ConfigService>.Instance, path);
        service.Current.AiApiKey = "sk-test-api-key-999";

        await service.SaveAsync();

        // 内存中仍保持明文；磁盘文件里必须是 dpapi: 密文。
        Assert.Equal("sk-test-api-key-999", service.Current.AiApiKey);
        var raw = await File.ReadAllTextAsync(path, Encoding.UTF8);
        Assert.DoesNotContain("sk-test-api-key-999", raw, StringComparison.Ordinal);
        Assert.Contains(SecretProtector.Prefix, raw, StringComparison.Ordinal);

        // 重新载入后自动解密还原。
        var reloaded = new ConfigService(NullLogger<ConfigService>.Instance, path);
        await reloaded.LoadAsync();
        Assert.Equal("sk-test-api-key-999", reloaded.Current.AiApiKey);
    }

    [Fact]
    public async Task SettingsExport_StripsAiApiKey_AndImportPreservesFavoritesAndIgnoredFolders()
    {
        var configPath = Path.Combine(_tempDir, "config.json");
        var exportPath = Path.Combine(_tempDir, "exported.json");

        var config = new ConfigService(NullLogger<ConfigService>.Instance, configPath);
        config.Current.AiApiKey = "sk-do-not-export";
        config.Current.Favorites.Add(@"C:\Work\Spec.md");
        config.Current.IgnoredDesktopFolders.Add(@"C:\Users\Test\Desktop\Temp");
        config.Current.BrowseSortBy = "Date";
        config.Current.BrowseSortDescending = true;
        await config.SaveAsync();

        var vm = CreateSettingsVm(config);
        await vm.ExportToAsync(exportPath);

        // 导出的 JSON 不得包含明文 Key 或密文 Key。
        var exportedText = await File.ReadAllTextAsync(exportPath, Encoding.UTF8);
        Assert.DoesNotContain("sk-do-not-export", exportedText, StringComparison.Ordinal);
        Assert.DoesNotContain(SecretProtector.Prefix, exportedText, StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(exportedText);
        Assert.Equal(string.Empty, doc.RootElement.GetProperty("aiApiKey").GetString());

        // 清空配置后再导入，确认 Favorites / IgnoredDesktopFolders / BrowseSort* 全部恢复。
        await config.ResetAsync();
        Assert.Empty(config.Current.Favorites);

        await vm.ImportFromAsync(exportPath);

        Assert.Single(config.Current.Favorites, @"C:\Work\Spec.md");
        Assert.Single(config.Current.IgnoredDesktopFolders, @"C:\Users\Test\Desktop\Temp");
        Assert.Equal("Date", config.Current.BrowseSortBy);
        Assert.True(config.Current.BrowseSortDescending);
    }

    private static SettingsViewModel CreateSettingsVm(IConfigService config)
        => new(
            config,
            new StubAutoStart(),
            new StubScanner(),
            new StubLauncher(),
            new StubUsage(),
            NullLogger<SettingsViewModel>.Instance);

    private sealed class StubAutoStart : IAutoStartService
    {
        public bool IsEnabled() => false;
        public void SetEnabled(bool enabled) { }
    }

    private sealed class StubScanner : IAppScannerService
    {
        public Task<IReadOnlyList<AppInfo>> ScanInstalledAppsAsync(bool forceRefresh = false)
            => Task.FromResult<IReadOnlyList<AppInfo>>(Array.Empty<AppInfo>());
        public Task<IReadOnlyList<AppInfo>> RefreshAsync()
            => Task.FromResult<IReadOnlyList<AppInfo>>(Array.Empty<AppInfo>());
        public Task<IReadOnlyList<AppInfo>> SearchAppsAsync(string keyword)
            => Task.FromResult<IReadOnlyList<AppInfo>>(Array.Empty<AppInfo>());
        public Task<string> AddToLaunchpadAsync(string sourcePath)
            => Task.FromResult(sourcePath);
    }

    private sealed class StubLauncher : IAppLauncherService
    {
        public void Launch(string path) { }
        public void OpenInExplorer(string path) { }
        public void OpenUri(string uri) { }
        public bool HasDefaultProgram(string path) => true;
    }

    private sealed class StubUsage : IUsageService
    {
        public void Record(string id) { }
        public int GetCount(string id) => 0;
        public Task LoadAsync() => Task.CompletedTask;
        public int Reset() => 0;
    }
}
