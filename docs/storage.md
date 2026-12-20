# Storage Infrastructure

SAF's storage infrastructure provides an **exchangeable key/value store** accessible to all plug-ins loaded by the same host instance. It stores both `string` and `byte[]` values, optionally namespaced by an "area".

## Interface

```csharp
namespace SAF.Common;

public interface IStorageInfrastructure
{
    // Write
    IStorageInfrastructure Set(string key, string value);
    IStorageInfrastructure Set(string area, string key, string value);
    IStorageInfrastructure Set(string key, byte[] value);
    IStorageInfrastructure Set(string area, string key, byte[] value);

    // Read
    string?  GetString(string key);
    string?  GetString(string area, string key);
    byte[]?  GetBytes(string key);
    byte[]?  GetBytes(string area, string key);

    // Delete
    IStorageInfrastructure Remove(string key);
    IStorageInfrastructure Remove(string area, string key);
    IStorageInfrastructure RemoveArea(string area);
}
```

The **area** parameter acts as a namespace. Two entries with the same key but different areas do not conflict.

---

## Available Implementations

Like messaging, each storage backend is a **plug-in**: its `PluginManifest` reads a configuration section and registers `IStorageInfrastructure`. You do not register storage in host code — you deploy the plug-in DLL (add it to your plugin discovery `IncludePatterns`) and provide its configuration section. `IStorageInfrastructure` lives in `SAF.Common.dll` (a public contract assembly, added to `PluginContractsSearchPattern` automatically by `AddSafHost()`), so it is imported into every plugin container.

> Load **one** storage plug-in per host. Loading several would register competing `IStorageInfrastructure` implementations. The Redis and NATS messaging plug-ins register a storage as well, so a host that uses one of them for messaging already has its storage plug-in. The C-DEngine messaging plug-in does not; its storage is the separate `SAF.Storage.Cde` plug-in.

### LiteDB

Embedded NoSQL database. Zero external dependencies, suitable for single-node deployments.

**Plug-in DLL:** `SAF.Storage.LiteDb.dll`

```json
{
  "LiteDb": { "ConnectionString": "Filename=app.db;Mode=Shared" }
}
```

`ConnectionString` follows the [LiteDB connection string format](https://www.litedb.org/docs/connection-string/). The plug-in also accepts the legacy section name `LiteDbConfiguration`.

### SQLite

Embedded relational database, using `Microsoft.Data.Sqlite.Core`. The package brings no native SQLite library: the application chooses one by referencing a SQLitePCLRaw bundle, usually `SQLitePCLRaw.bundle_e_sqlite3`, the bundle that `Microsoft.Data.Sqlite` brings. With it, Windows, Linux, macOS x64 (`osx-x64`), and native Apple Silicon (`osx-arm64`) are supported. Apple Silicon applications do not need Rosetta or `SQLite.Interop.dll`. Deploy the bundle's native runtime assets with your application; for a self-contained Apple Silicon deployment, publish with `dotnet publish -r osx-arm64 --self-contained true`.

Reference the bundle in the project that references `SAF.Storage.SQLite`, so that both end up in the same folder. Reference only one bundle per application: each ships its own `SQLitePCLRaw.batteries_v2.dll`, and only one of them ends up in the output folder. Packages such as `Microsoft.Data.Sqlite` and `Microsoft.EntityFrameworkCore.Sqlite` bring `SQLitePCLRaw.bundle_e_sqlite3` themselves; next to another bundle, reference their `.Core` packages instead. Without a bundle, resolving the storage fails with `You need to call SQLitePCL.raw.SetProvider()`.

**Plug-in DLL:** `SAF.Storage.SQLite.dll`

```json
{
    "SQLite": { "ConnectionString": "Data Source=app.db;" }
}
```

The plug-in also accepts the legacy section name `SQLiteConfiguration`. Both sections and `AddSQLiteStorageInfrastructure(...)` remain unchanged.

Connection strings use the [Microsoft.Data.Sqlite syntax](https://learn.microsoft.com/dotnet/standard/data/sqlite/connection-strings), for example `Data Source=app.db;Mode=ReadWriteCreate;` or `Data Source=:memory:;`. SAF transparently removes the legacy `Version` option (including `Version=3`, case-insensitively) during registration. Existing configurations containing it continue to work. Other provider-specific options must be converted to their Microsoft.Data.Sqlite equivalents; unsupported keywords cause an `ArgumentException` when the storage service is resolved.

Existing SQLite database files remain readable and writable without schema or data migration. The table layout is unchanged: one table per area, with `id string PRIMARY KEY`, `stringValue TEXT`, and `bytesValue BLOB`. Global calls use the `global` table. Dots and slashes in legacy area names still become underscores. Area names are quoted as SQL identifiers, so names containing spaces, hyphens, quotes, or other SQL syntax are stored as ordinary tables and cannot alter the executed statement; such names previously failed or were interpreted as SQL. Missing keys and reads of the other value type return `null`; overwriting a key replaces the old value, including when switching between string and binary values. Area names are case-insensitive, matching SQLite table names: `MyArea` and `myarea` address the same area. Key removal and area removal are unchanged, and the global area cannot be removed under any spelling (for example `GLOBAL`). Null keys and values are stored and looked up as SQL `NULL`, as before.

All operations on the shared connection, including reads and disposal, are serialized. Concurrent storage calls are supported, but a sequence of calls is not an atomic transaction. Do not use storage after disposal or access its connection independently while storage is in use. Disposing the storage (for example by disposing the service provider) releases the database file, so it can be moved or deleted afterwards, even though Microsoft.Data.Sqlite pools connections by default.

**Encrypted databases:** Whether a database can be encrypted depends on the bundle. `e_sqlite3` does not support encryption: a connection string with a `Password` option fails with an `InvalidOperationException` when the storage service is resolved, and databases encrypted with System.Data.SQLite cannot be opened. Decrypt such a database with your previous SAF version before upgrading, or keep using that version.

With a bundle that supports encryption, such as `SQLite3MC.PCLRaw.bundle` (SQLite3 Multiple Ciphers), Microsoft.Data.Sqlite passes the `Password` option to SQLite as the key. Choose the cipher as the bundle documents it, for SQLite3 Multiple Ciphers for example in a URI file name: `Data Source=file:app.db?cipher=sqlcipher&legacy=4;Password=...;`. Build the connection string with `SqliteConnectionStringBuilder`, which quotes a key containing `;` or quotes. A wrong key fails with `SqliteException` (`SQLite Error 26: 'file is not a database'`) when the storage service is resolved, a missing key at the first storage call. Keep the key out of plain configuration files, for example by putting the whole connection string into the [secret store](./secret-store.md#transparent-configuration-resolution) and referring to it from `SQLite:ConnectionString`.

**Breaking change for direct construction:** `Storage(System.Data.SQLite.SQLiteConnection)` is replaced by `Storage(Microsoft.Data.Sqlite.SqliteConnection)`. This is a source and binary breaking change and belongs in the next major release. Consumers that instantiate `Storage` directly must replace the connection type and rebuild; consumers using DI or configuration do not need to change their registration. A directly constructed `SqliteConnection` must already use Microsoft.Data.Sqlite syntax (omit `Version=3`); SAF's legacy-option handling applies to `AddSQLiteStorageInfrastructure(...)` and the configuration path.

### C-DEngine

Keeps each area in the persistent storage cache of [C-DEngine](https://github.com/TRUMPF-IoT/C-DEngine), as the file `ClientBin/cache/saf.<area>.storage` below C-DEngine's ClientBin root directory, by default the host's base directory (see [Moving the ClientBin folder](#moving-the-clientbin-folder)). Entries are held in memory and written to the file every few seconds and when the host shuts down.

**Package / plug-in DLL:** `SAF.Storage.Cde` (`SAF.Storage.Cde.dll`)

```json
{
  "Cde": { /* C-DEngine options */ }
}
```

The plug-in reads the same `Cde` section as the C-DEngine messaging plug-in `SAF.Messaging.Cde`, from the plugin settings file with a fallback to the host configuration, and runs on the same C-DEngine node: there is one node per process, started by whichever of the two plug-ins needs it first. The storage plug-in also works on its own, for example next to Redis messaging. As with the messaging plug-in, a live reload is not supported while it is loaded.

If you load both C-DEngine plug-ins, deploy them to the **host's base directory** (`AppContext.BaseDirectory`), preferably through a `PackageReference` in the host. A shared plug-in folder outside the base directory is **not** enough, because every plug-in assembly there gets its own `AssemblyLoadContext` with its own copy of C-DEngine. See [C-DEngine](./messaging.md#c-dengine) in the messaging documentation for the details and the error you get otherwise.

#### Moving the ClientBin folder

To keep the `ClientBin` folder outside the host's base directory, for example on a data drive, pass C-DEngine's start argument `ClientBinRootDirectory` as an additional argument. The name is case-sensitive:

```json
{
  "Cde": {
    "AdditionalArguments": { "ClientBinRootDirectory": "D:\\SafData" }
  }
}
```

C-DEngine then writes the storage areas to `D:\SafData\ClientBin\cache\`. A relative path is relative to the host's base directory. The setting applies to the whole C-DEngine node, so the messaging plug-in uses the same folder.

The `ClientBin` folder also holds the identity of the C-DEngine node (`cache/TheProvInfo.cdeTPI`). Before you set or change the argument on an existing installation, stop the host and move the whole `ClientBin` folder to the new location. Otherwise the node starts with empty storage areas and announces itself under a new node ID. Make sure the account the host runs under can write to the new location.

### Redis

The `SAF.Messaging.Redis` plug-in registers `IStorageInfrastructure` alongside its messaging factory. Load `SAF.Messaging.Redis.dll` and configure the shared `Redis` section — the same connection backs both messaging and storage. Suitable for shared state across multiple host instances.

**Plug-in DLL:** `SAF.Messaging.Redis.dll`

```json
{
  "Redis": { "ConnectionString": "localhost:6379" }
}
```

### NATS (JetStream KV)

The `SAF.Messaging.NATS` plug-in registers NATS JetStream-backed `IStorageInfrastructure` alongside its messaging factory. Load `SAF.Messaging.NATS.dll` and configure the shared `Nats` section.

**Plug-in DLL:** `SAF.Messaging.NATS.dll`

```json
{
  "Nats": { "Url": "nats://localhost:4222" }
}
```

---

## How-To: Store and Retrieve Data

```csharp
public class DeviceStateService(IStorageInfrastructure storage)
{
    private const string Area = "DeviceState";

    public void SaveTemperature(string deviceId, double celsius)
    {
        storage.Set(Area, $"temperature:{deviceId}", celsius.ToString("F2"));
    }

    public double? GetTemperature(string deviceId)
    {
        var raw = storage.GetString(Area, $"temperature:{deviceId}");
        return raw is null ? null : double.Parse(raw);
    }

    public void RemoveDevice(string deviceId)
    {
        storage.Remove(Area, $"temperature:{deviceId}");
    }
}
```

The fluent API allows chaining multiple writes:

```csharp
storage
    .Set("config", "retries", "3")
    .Set("config", "timeout", "5000")
    .Set("config", "endpoint", "https://api.example.com");
```

---

## How-To: Store Binary Data

```csharp
public class BlobStore(IStorageInfrastructure storage)
{
    public void Save(string name, byte[] data) =>
        storage.Set("blobs", name, data);

    public byte[]? Load(string name) =>
        storage.GetBytes("blobs", name);
}
```

---

## How-To: Implement a Custom Storage Infrastructure

Create a class implementing `IStorageInfrastructure`:

```csharp
public class InMemoryStorage : IStorageInfrastructure
{
    private readonly Dictionary<string, string> _data = new();

    private static string Key(string area, string key) => $"{area}::{key}";

    public IStorageInfrastructure Set(string key, string value)
    {
        _data[key] = value;
        return this;
    }

    public IStorageInfrastructure Set(string area, string key, string value)
    {
        _data[Key(area, key)] = value;
        return this;
    }

    public IStorageInfrastructure Set(string key, byte[] value) =>
        Set(key, Convert.ToBase64String(value));

    public IStorageInfrastructure Set(string area, string key, byte[] value) =>
        Set(area, key, Convert.ToBase64String(value));

    public string? GetString(string key) =>
        _data.TryGetValue(key, out var v) ? v : null;

    public string? GetString(string area, string key) =>
        GetString(Key(area, key));

    public byte[]? GetBytes(string key)
    {
        var s = GetString(key);
        return s is null ? null : Convert.FromBase64String(s);
    }

    public byte[]? GetBytes(string area, string key) =>
        GetBytes(Key(area, key));

    public IStorageInfrastructure Remove(string key)
    {
        _data.Remove(key);
        return this;
    }

    public IStorageInfrastructure Remove(string area, string key) =>
        Remove(Key(area, key));

    public IStorageInfrastructure RemoveArea(string area)
    {
        var prefix = $"{area}::";
        foreach (var k in _data.Keys.Where(k => k.StartsWith(prefix)).ToList())
            _data.Remove(k);
        return this;
    }
}
```

Register it from a plug-in's `PluginManifest`, so `IStorageInfrastructure` becomes an imported public service for all other plugins:

```csharp
public class PluginManifest : IPluginManifest
{
    public void ConfigureServices(IPluginSystemHostContext context, IServiceCollection pluginServices)
        => pluginServices.AddSingleton<IStorageInfrastructure, InMemoryStorage>();
}
```

Deploy the plug-in DLL by adding it to your plugin discovery `IncludePatterns`.

---

## Areas vs Global Keys

| Call | Effective key |
|---|---|
| `Set("mykey", value)` | `"mykey"` |
| `Set("myarea", "mykey", value)` | area-namespaced key |
| `Remove("mykey")` | removes global `"mykey"` |
| `RemoveArea("myarea")` | removes all keys in the area |

Use areas to avoid key collisions between plugins that share the same storage instance.
