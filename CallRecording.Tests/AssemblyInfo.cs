using Xunit;

// ConfigurationHelper 是进程级静态状态，测试之间必须串行，避免临时配置路径互相覆盖。
[assembly: CollectionBehavior(DisableTestParallelization = true)]
