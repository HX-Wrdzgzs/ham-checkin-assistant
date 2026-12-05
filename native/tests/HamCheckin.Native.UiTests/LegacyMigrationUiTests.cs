using System.IO;
using HamCheckin.Native.App.ViewModels;
using HamCheckin.Native.Core.Catalogs;
using Xunit;

namespace HamCheckin.Native.UiTests;

public sealed class LegacyMigrationUiTests
{
    [Fact]
    public async Task PreflightBlockedStatusShowsNotCheckedWithoutSourceProbing()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "HAMCheckin.Native.UiTests", $"legacy-migration-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        MainViewModel? viewModel = null;
        try
        {
            viewModel = new MainViewModel(
                new CatalogService(),
                null,
                catalogDataRoot: root,
                importLegacyDatabase: true);
            var missingPath = Path.Combine(root, "missing.db");

            var preflight = await viewModel.PreflightLegacyMigrationAsync(missingPath);

            Assert.NotNull(preflight);
            Assert.False(preflight.CanImport);
            Assert.Contains($"所选源：{missingPath}", viewModel.LegacyMigrationStatus);
            Assert.Contains("迁移平台门：BlockedUnsupportedPlatform", viewModel.LegacyMigrationStatus);
            Assert.Contains("源存在性：未检查（NotChecked；未访问源路径）", viewModel.LegacyMigrationStatus);
            Assert.Contains("Schema：NotRead(", viewModel.LegacyMigrationStatus);
            Assert.Contains("迁移版本：NotRead(", viewModel.LegacyMigrationStatus);
            Assert.Contains("只读指纹：NotRead(", viewModel.LegacyMigrationStatus);
            Assert.Contains("SHA-256：NotRead(", viewModel.LegacyMigrationStatus);
            Assert.Contains("行数：NotRead(", viewModel.LegacyMigrationStatus);
            Assert.DoesNotContain("缺失", viewModel.LegacyMigrationStatus);
            Assert.DoesNotContain("未找到", viewModel.LegacyMigrationStatus);
            Assert.DoesNotContain("存在且可迁移", viewModel.LegacyMigrationStatus);
            Assert.False(Directory.Exists(Path.Combine(root, "backup")));

            await viewModel.PreflightLegacyMigrationAsync("");
            Assert.Contains("所选源：（未选择）", viewModel.LegacyMigrationStatus);
        }
        finally
        {
            if (viewModel is not null)
            {
                await viewModel.DisposeAsync();
            }
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
