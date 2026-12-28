using System.Security.Cryptography;
using System.Text;
using Eden.World.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Eden.Protocol.Tests.Fixtures;

internal sealed record TestWorldSeed(byte[] Catalog, byte[] World)
{
    private static readonly Lazy<string> BuildFingerprint = new(() =>
    {
        string directory = AppContext.BaseDirectory;
        string[] inputs =
        [
            .. Directory.GetFiles(directory, "Eden*.dll"),
            Path.Combine(directory, "Eden.Protocol.Tests.deps.json"),
            .. Directory.GetFiles(Path.Combine(directory, "content"), "*.json*", SearchOption.AllDirectories),
            .. Directory.GetFiles(Path.Combine(directory, "Fixtures"), "*.json"),
        ];
        return Fingerprint(inputs);
    });
    private static readonly Lazy<TestWorldSeed> Shared = new(() => Load(Path.Combine(TestDirectory.Root, "seeds"), BuildFingerprint.Value));

    internal static TestWorldSeed Default => Shared.Value;

    internal static TestWorldSeed ForFixture(string name, Action<WorldDatabase> prepare) =>
        Load(Path.Combine(TestDirectory.Root, "seeds", name), BuildFingerprint.Value, prepare);

    internal static string Fingerprint(IEnumerable<string> paths)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string path in paths.Order(StringComparer.Ordinal))
        {
            hash.AppendData(Encoding.UTF8.GetBytes(Path.GetFileName(path)));
            using var stream = File.OpenRead(path);
            hash.AppendData(SHA256.HashData(stream));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal void CopyTo(WorldDatabase database)
    {
        File.WriteAllBytes(database.CatalogPath, Catalog);
        File.WriteAllBytes(database.Path, World);
    }

    internal static TestWorldSeed Load(string root, string fingerprint, Action<WorldDatabase>? prepare = null)
    {
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, fingerprint);
        string mutexKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path))));
        using Mutex mutex = new(false, "EdenTestSeed-" + mutexKey);
        bool acquired;
        try
        {
            acquired = mutex.WaitOne(TimeSpan.FromMinutes(1));
        }
        catch (AbandonedMutexException)
        {
            acquired = true;
        }
        if (!acquired)
        {
            throw new TimeoutException("Another test process did not finish preparing the Eden seed.");
        }
        try
        {
            if (Read(path) is { } cached)
            {
                return cached;
            }
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
            string staging = Path.Combine(root, fingerprint + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            try
            {
                WorldDatabase database = new(Path.Combine(staging, "source.sqlite"));
                if (prepare is null)
                {
                    TestCatalog.Create(database.CatalogPath);
                    WorldInitialization.Initialize(database);
                    using WorldDbContext world = new(database.Path);
                    world.Database.ExecuteSqlRaw("DELETE FROM WorldTestingGrant; DELETE FROM WorldWallet");
                }
                else
                {
                    Default.CopyTo(database);
                    prepare(database);
                }
                // Backup includes committed WAL pages and produces standalone snapshots.
                Snapshot(database.CatalogPath, Path.Combine(staging, "catalog.seed"));
                Snapshot(database.Path, Path.Combine(staging, "world.seed"));
                byte[] catalog = File.ReadAllBytes(Path.Combine(staging, "catalog.seed"));
                byte[] worldBytes = File.ReadAllBytes(Path.Combine(staging, "world.seed"));
                File.WriteAllLines(Path.Combine(staging, "checksums"), [Checksum(catalog), Checksum(worldBytes)]);
                foreach (string source in Directory.GetFiles(staging, "*.sqlite*"))
                {
                    File.Delete(source);
                }
                Directory.Move(staging, path);
                return new(catalog, worldBytes);
            }
            finally
            {
                if (Directory.Exists(staging))
                {
                    Directory.Delete(staging, recursive: true);
                }
            }
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private static TestWorldSeed? Read(string path)
    {
        try
        {
            byte[] catalog = File.ReadAllBytes(Path.Combine(path, "catalog.seed"));
            byte[] world = File.ReadAllBytes(Path.Combine(path, "world.seed"));
            string[] checksums = File.ReadAllLines(Path.Combine(path, "checksums"));
            return checksums.Length == 2 && checksums[0] == Checksum(catalog) && checksums[1] == Checksum(world)
                ? new(catalog, world)
                : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static string Checksum(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static void Snapshot(string source, string destination)
    {
        using SqliteConnection input = new(
            new SqliteConnectionStringBuilder
            {
                DataSource = source,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString()
        );
        using SqliteConnection output = new(new SqliteConnectionStringBuilder { DataSource = destination, Pooling = false }.ToString());
        input.Open();
        output.Open();
        input.BackupDatabase(output);
    }
}
