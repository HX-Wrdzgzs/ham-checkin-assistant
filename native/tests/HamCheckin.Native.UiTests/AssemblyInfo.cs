using Xunit;

// NativeStore 与多个测试的清理路径会调用进程级 SqliteConnection.ClearAllPools()，
// 并行执行的测试类会互相清掉正在使用的池化连接，因此本程序集内测试类必须串行运行。
[assembly: CollectionBehavior(DisableTestParallelization = true)]
