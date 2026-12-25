using System.IO;
using HamCheckin.Native.App.ViewModels;
using HamCheckin.Native.Core;
using HamCheckin.Native.Core.Storage;
using HamCheckin.Native.Core.Training;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HamCheckin.Native.UiTests;

[CollectionDefinition("Training view model state", DisableParallelization = true)]
public sealed class TrainingViewModelStateCollectionDefinition
{
}

/// <summary>
/// P2b 状态断言：训练数据页的 Loading/Error 标志只由真实读取结果驱动。
/// 仅用独立临时数据根，不碰生产库/网络/Excel，也不读写 Windows 文本缩放设置。
/// </summary>
[Collection("Training view model state")]
public sealed class TrainingViewModelStateTests
{
    [Fact]
    public void NewTrainingViewModelStartsIdleWithoutError()
    {
        var viewModel = new TrainingViewModel(null, null, static () => null);

        Assert.False(viewModel.IsLoading);
        Assert.False(viewModel.HasError);
    }

    [Fact]
    public async Task ReloadAsyncOnSuccessEndsNotLoadingAndWithoutError()
    {
        var root = CreateRoot();
        try
        {
            var databasePath = Path.Combine(root, "native.db");
            var store = new NativeStore(databasePath);
            await store.InitializeAsync();
            var viewModel = new TrainingViewModel(
                new TrainingDataStore(databasePath), null, static () => null);
            var notifications = new List<string>();
            viewModel.PropertyChanged += (_, args) => notifications.Add(args.PropertyName ?? string.Empty);

            Assert.False(viewModel.IsLoading);
            Assert.False(viewModel.HasError);

            await viewModel.ReloadAsync();

            Assert.False(viewModel.IsLoading);
            Assert.False(viewModel.HasError);
            Assert.Empty(viewModel.Samples);
            Assert.True(notifications.Count(name => name == nameof(TrainingViewModel.IsLoading)) >= 2,
                "ReloadAsync 应先把 IsLoading 置 true、结束后置 false 并各通知一次。");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Cleanup(root);
        }
    }

    [Fact]
    public async Task ReloadAsyncWhenStoreThrowsSetsHasErrorWithNonEmptyStatusAndClearsLoading()
    {
        var root = CreateRoot();
        try
        {
            // 空 SQLite 文件没有训练表，GetStatisticsAsync 必然抛 SqliteException，模拟读取失败。
            var databasePath = Path.Combine(root, "no-schema.db");
            File.WriteAllBytes(databasePath, Array.Empty<byte>());
            var viewModel = new TrainingViewModel(
                new TrainingDataStore(databasePath), null, static () => null);
            var hasErrorRaised = false;
            viewModel.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(TrainingViewModel.HasError) && viewModel.HasError)
                {
                    hasErrorRaised = true;
                }
            };

            await viewModel.ReloadAsync();

            Assert.True(viewModel.HasError);
            Assert.False(string.IsNullOrWhiteSpace(viewModel.PageStatus));
            Assert.Contains("训练数据读取失败", viewModel.PageStatus);
            Assert.False(viewModel.IsLoading);
            Assert.True(hasErrorRaised, "HasError 变为 true 时应发出 PropertyChanged 通知以驱动 Error 横幅。");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Cleanup(root);
        }
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "HAMCheckin.Native.UiTests", $"training-vm-state-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    private static void Cleanup(string root)
    {
        try
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
