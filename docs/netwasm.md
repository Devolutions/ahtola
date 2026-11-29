# NetWasm (WASI WebAssembly)

[NetWasm](https://www.netwasm.com/) is an independent, ahead-of-time .NET-to-WebAssembly
compiler and runtime. It compiles only the reachable program into a WASI 0.3 component (or a raw
core module) that runs under Wasmtime, Node, or a browser host. It is not Mono, CoreCLR, or
Blazor.

Ahtola is pure managed code, so it needs no companion package for NetWasm. A NetWasm app
references the ordinary `Devolutions.Ahtola.Data.Sqlite` package. NuGet picks its `net10.0`
assets for the `net10.0-netwasm` target framework, and the engine is compiled into the component
along with the app.

> Ahtola and NetWasm are both pre-1.0. NetWasm has its own license terms: it is free for
> individuals, education, OSI open-source projects, and organizations under its size thresholds.
> Larger organizations need a sponsorship tier. Check [its licensing](https://www.netwasm.com/)
> before you ship with it.

## Quick start

```xml
<Project Sdk="NetWasm.Sdk/0.15.2">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0-netwasm</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Devolutions.Ahtola.Data.Sqlite" Version="0.8.0-*" />
  </ItemGroup>
</Project>
```

```csharp
using Ahtola.Data.Sqlite;

var path = Path.Combine(Path.GetTempPath(), "app.db");
using var connection = new SqliteConnection($"Data Source={path}");
connection.Open();

using var command = connection.CreateCommand();
command.CommandText = """
    CREATE TABLE IF NOT EXISTS note(id INTEGER PRIMARY KEY, body TEXT NOT NULL);
    INSERT INTO note(body) VALUES ($body);
    SELECT count(*) FROM note;
    """;
command.Parameters.AddWithValue("$body", "hello from WASI");
Console.WriteLine(command.ExecuteScalar());
```

```powershell
dotnet run                                   # NetWasm's pinned Node host
dotnet publish -c Release -o publish/local
wasmtime run --dir . publish/local/App.wasm  # NetWasm's documented Wasmtime invocation
```

The repository gate runs NetWasm's Node host. Wasmtime is NetWasm's documented alternative but is
not exercised here.

NetWasm requires the .NET 10.0.303 SDK or newer. The first restore downloads NetWasm's host tools.

## What works

Everything below is exercised inside a real NetWasm component by
[`samples/NetWasmConsumer`](../samples/NetWasmConsumer/Program.cs):

| Area | Status |
| --- | --- |
| `Ahtola.Data.Sqlite` facade and core `AhtolaConnection` | Supported: commands, parameters, typed readers, transactions, async APIs. |
| Multi-statement command text | Supported for local databases. It runs through an internal statement batch that does not use `System.Data.Common.DbBatch`, which NetWasm does not ship. |
| In-memory databases | Supported. |
| File-backed databases | Supported in directories the host grants: rollback journal and `journal_mode=WAL`, checkpoints, read-only opens. |
| Several connections to one file | Supported within one NetWasm instance, with SQLite locking semantics (a second writer gets `SQLITE_BUSY`). |
| Page encryption | Supported: AEGIS (managed) and AES-GCM, byte-compatible with desktop files. |
| SQL surface | Same managed engine as desktop. The probe covers JSON functions, recursive CTEs, aggregates, and `printf`. Other areas compile in but are not separately exercised under NetWasm. |

## Platform model and limits

WASI has no advisory file locks and no shared memory mapping, and a NetWasm component is
single-threaded. On WASI (`OperatingSystem.IsWasi()`), Ahtola therefore swaps in two
process-local stand-ins and leaves every other platform unchanged:

- **Process-local byte-range locks.** SQLite's main-file and WAL role locks are kept in a
  per-process table with Linux OFD semantics: each handle owns its ranges, a handle re-locking a
  range converts it, and closing a handle releases its locks. The connections of one instance
  exclude each other exactly as they do on desktop.
- **Heap-backed WAL index.** The `-shm` WAL index lives in process memory shared by every
  connection to that file. The `-shm` file is still created because it carries the locks. When
  the last connection closes, the index is rebuilt from the WAL on the next open, as SQLite does
  with a stale `-shm`.
- **File identity is the canonical path.** WASI exposes no device or inode numbers, so hard-link
  aliases of one database are not detected.

What follows from that:

- **One process per database file.** Nothing can exclude a second process. Do not open the same
  database from two WASI instances at once, or from a WASI instance and a native process at
  once. SQLite's own WASI builds have the same restriction. Sequential use is fine: the file is a
  standard SQLite database.
- **Host-granted directories only.** NetWasm only reaches preopened directories. `dotnet run`
  grants the working directory and a private temporary directory (`Path.GetTempPath()`). Under
  Wasmtime, pass `--dir`.
- **Remote (Hrana) multi-statement command text** still goes through the public `AhtolaBatch`
  (a `DbBatch`) so each statement can carry its remote condition. On NetWasm it throws
  `TypeLoadException`. Single statements over remote connections are unaffected. `DbBatch`,
  `AhtolaBatch`, and `SqliteBatch` themselves are unavailable on NetWasm for the same reason.
- **Not covered here:** the browser OPFS package (`Devolutions.Ahtola.Data.Sqlite.Browser`
  targets .NET's own `browser-wasm` runtime), EF Core (not validated under NetWasm), embedded
  replicas, and anything that needs threads.

## Known NetWasm 0.15.2 host issue on Windows

NetWasm's local Node host compares `realpath()` results against `"<root>/"` when it checks that a
file is inside a preopened directory. On Windows, `realpath()` returns backslash paths, so every
file under a granted directory is refused and opens fail with `UnauthorizedAccessException`. This
is not specific to Ahtola: a bare `File.WriteAllText` fails the same way. Wasmtime and Linux/macOS
hosts are unaffected. `scripts/Invoke-NetWasmConsumer.ps1` runs a path-normalized copy of the
launcher on Windows until the host is fixed. The workaround switches itself off once the faulty
expression is gone. Tracked upstream as
[zion-sati/NetWasm#274](https://github.com/zion-sati/NetWasm/issues/274).

## Validation gate

```powershell
./build.ps1 validate-netwasm
```

The gate packs the local packages, builds `samples/NetWasmConsumer` against them, and fails if the
NetWasm compiler reports any reachable API it lacks (`NW1016`) other than the remote-batch path
above. It then runs the component and requires `PASS: netwasm-consumer`. The gate is opt-in and
not part of `./build.ps1 test`, because the NetWasm SDK downloads about 90 MB of host tools and
compiling the engine takes several minutes and several GB of memory. For an inner loop against
the source tree:

```powershell
pwsh ./scripts/Invoke-NetWasmConsumer.ps1 -UseProjectReferences -Configuration Debug
```

By default the gate compiles the sample with NetWasm's Debug codegen. The Ahtola assemblies it
consumes are still the packed Release builds, so this is the IL that package consumers compile.
`-Configuration Release` adds NetWasm's `-Oz` optimization pass. For the full engine, that pass
takes more than ten minutes and well over 10 GB of memory.

Several engine adjustments came out of NetWasm bring-up and apply on every platform. None of them
changes behavior:

- The facade's local multi-statement path no longer touches `DbBatch`, through
  `LocalStatementBatch`, which `AhtolaBatch` also uses for local execution.
- `EmbeddedDatabase.TryEstimateStat4EqualityRows` and `SqliteManagedFileOwnership.AcquireExclusive`
  moved their `try`/`catch` blocks into small helpers. NetWasm 0.15 fails with `NW1011`
  ("reachable original blocks were not emitted") on a `catch` that returns or rethrows from
  inside an enclosing `foreach` or `lock`. If a new `NW1011` appears, apply the same extraction.
  Tracked upstream as [zion-sati/NetWasm#275](https://github.com/zion-sati/NetWasm/issues/275),
  which fails at `None`, `O0`, and `O1`. The related
  [zion-sati/NetWasm#271](https://github.com/zion-sati/NetWasm/issues/271) fails at `Oz` and is
  fixed for NetWasm 0.16.0.
