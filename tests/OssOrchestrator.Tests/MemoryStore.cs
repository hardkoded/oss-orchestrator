using OssOrchestrator.Agent;

namespace OssOrchestrator.Tests;

/// <summary>A store in memory. It hands out its own documents, so a change shows without a save.</summary>
internal sealed class MemoryStore(ConfigDoc config) : IConfigStore
{
    public LocalDoc Local { get; } = new();
    public int LocalSaves { get; private set; }
    public Task<ConfigDoc> LoadConfigAsync(string panelReposPath) => Task.FromResult(config);
    public Task SaveConfigAsync(ConfigDoc doc) => Task.CompletedTask;
    public Task<LocalDoc> LoadLocalAsync() => Task.FromResult(Local);
    public Task SaveLocalAsync(LocalDoc doc) { LocalSaves++; return Task.CompletedTask; }
}
