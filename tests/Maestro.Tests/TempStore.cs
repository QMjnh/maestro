using System.Runtime.CompilerServices;

namespace Maestro.Tests;

/// <summary>Points Store at an empty temp folder. Tests that use it run one at a time, because Store is static.</summary>
public sealed class TempStore : IDisposable
{
    public string Dir { get; } = Directory.CreateTempSubdirectory("maestro-tests-").FullName;

    public TempStore() => Store.Dir = Dir;

    // Before any test runs, so not even one that forgets this fixture can reach the user's own files.
    [ModuleInitializer]
    internal static void Initialize() => _ = new TempStore();

    public void Dispose() => Directory.Delete(Dir, recursive: true);
}

[CollectionDefinition("Store", DisableParallelization = true)]
public sealed class StoreCollection;
