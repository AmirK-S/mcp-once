using McpOnce.Harness;

namespace McpOnce.Tests;

public sealed class BedFixture : IAsyncLifetime
{
    public TestBed Bed { get; private set; } = null!;
    public async Task InitializeAsync() => Bed = await TestBed.StartAsync();
    public async Task DisposeAsync() => await Bed.DisposeAsync();
}

/// <summary>All tests share one Postgres and run one at a time: they truncate the same tables.</summary>
[CollectionDefinition("bed")]
public sealed class BedCollection : ICollectionFixture<BedFixture>;
