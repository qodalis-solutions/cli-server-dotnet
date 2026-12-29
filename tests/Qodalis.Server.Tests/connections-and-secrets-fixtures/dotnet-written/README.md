# Files written by the .NET server (3.1.0)

Everything in this folder was **written by server-dotnet at commit `7957d7d6`** with this server's own code (no hand-built JSON): the generator is
`tests/Qodalis.Server.Tests/Secrets/ParityFixtureWriter.cs`. Layout and manifest: Node's `src/__tests__/fixtures/README-parity.md` (the `dotnet` field of
`manifest.json` is the writing commit). Demo values only: the master key is 32 bytes of `0x07`, the export passphrase is `demo-passphrase-123`.

Beyond the minimum layout: the store also holds a `keyvalue`, a `json`, a `certificate` and a `file` secret (`manifest.store.types` names the type of each),
and `mounts/mounts.json` holds one mount (`manifest.mounts`). `manifest.connections.connectionString` is the URL form Node composes (as in Node's own manifest);
`connectionStrings.dotnet` is the string this server composes (an ADO.NET string), which the .NET reader checks. The export file is `export/secrets-export.qd`.

To write them again (explicit; the test is skipped without the variable), from the root of this repository:

```
DOTNET_ROLL_FORWARD=Major QD_WRITE_PARITY_FIXTURES=$PWD/tests/Qodalis.Server.Tests/connections-and-secrets-fixtures/dotnet-written \
  QD_FIXTURE_COMMIT=$(git rev-parse --short HEAD) \
  dotnet test tests/Qodalis.Server.Tests -c Release --filter "FullyQualifiedName~ParityFixtureWriter"
```

Read back by `SecretsDotnetWrittenTests` (and by Node's `secrets-parity-read.test.ts` once copied to `src/__tests__/fixtures/dotnet-written/`). The sets 3.0.0 wrote are in
`../3.0.0/` (frozen: an install upgrading from 3.0.0 has files like these), read by `Secrets30*WrittenTests`.
