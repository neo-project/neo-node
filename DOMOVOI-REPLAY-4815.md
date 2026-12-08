# Reproducible Testnet stop at Domovoi (#4815)

This experimental neo-node branch adds the optional `NEO_IMPORT_STOP_HEIGHT` environment variable. The offline package import loop submits no block above that inclusive height. After confirming the exact persisted height, Neo-CLI closes `NeoSystem`, writes `import-stopped.txt`, and exits before starting P2P. If the package ends early, the importer fails rather than treating an incomplete run as success. `import-progress.csv` reports the latest height every 10,000 blocks and at the stop.

Set `NeoProjectPath` at build time to the matching instrumented Neo checkout, for example:

```powershell
dotnet publish src/Neo.CLI/Neo.CLI.csproj -c Release -o <output-dir> -p:NeoProjectPath=<path-to-Neo.csproj>
```

Run the published executable from a fresh directory containing a hardlink or copy of the verified Testnet `chain.0.acc.zip`:

```powershell
$env:NEO_IMPORT_STOP_HEIGHT = '4144000'
$env:NEO_DOMOVOI_TRACE_PATH = '<absolute-path-to-trace.csv>'
& <output-dir>/neo-cli.exe --config <output-dir>/config.testnet.json --background
```

Use separate working directories and Neo builds for the baseline and modern branches. Keep block verification enabled (do not pass `--noverify`). The `--background` flag prevents the console from closing the database while the asynchronous import is running. The import stops at Testnet `HF_Domovoi` height 4,144,000. Validate both `import-stopped.txt` files and persisted heights before comparing databases.
