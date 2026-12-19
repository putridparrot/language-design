namespace Piper.Tests;

/// <summary>
/// The tests that run programs with the data plugin, one at a time. Each such program registers its providers
/// (<c>sqlite</c>, …) as it starts, in Piper.Runtime's registry, which every program the tests run in this process
/// shares. Two at once would race: one's provider, made from its own copy of Piper.Data, could make the other's
/// <c>DatabaseClusterMembership</c>, which the other then doesn't recognise as its type. Every test class running a
/// program with the data plugin goes in this collection.
/// </summary>
[CollectionDefinition("data plugin")]
public sealed class DataPluginCollection;
