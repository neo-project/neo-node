# neo-tui

Cross-platform console UI for **neo-cli** (Windows, Linux, macOS).

It starts the same `MainService` node as `neo-cli`, loads plugins from `Plugins/` the same way, then shows the live **show state** dashboard.

- Live **node status** (block height, mempool, peers, sync) — same data as `show state`
- **CONNECTED PEERS** from `LocalNode` (Up/Down to scroll when there are more than five)
- Command **output popup** on this console with **Please wait** until the command finishes, then **Rerun command** or **Close**
- Category **menus** (`M` / Enter from the status screen)
- **Command palette** of every `[ConsoleCommand]`, including plugin commands
- **Line editor** with history, Tab complete, Ctrl+A/E/U
- Direct `System.CommandLine` subcommands (`neo-tui help`, `neo-tui show block 1`, …)

## Run (from repo)

```bash
dotnet run --project src/Neo.ConsoleUI
```

Or after build:

```bash
dotnet build src/Neo.ConsoleUI/Neo.ConsoleUI.csproj
# output: src/Neo.ConsoleUI/bin/Debug/net10.0/neo-tui.dll
dotnet src/Neo.ConsoleUI/bin/Debug/net10.0/neo-tui.dll
```

Startup flags match neo-cli: `--config`/`-c`, `--wallet`/`-w`, `--password`/`-p`, `--db-engine`, `--db-path`, `--plugins`, `--noverify`.

The working directory is the exe folder so `Plugins/`, `config.json`, and auto-install zips resolve the same way as neo-cli. On build, each plugin is copied next to the binary: `bin/$(Configuration)/$(TargetFramework)/Plugins/<Name>/` (the folder is created if it is missing). Extra plugins can still be installed at runtime (`--plugins RpcServer` or the `install` command).

## Screenshots

Wide status dashboard — 2×2 metrics, sync bar, **CONNECTED PEERS** on the right (title on the time row, table aligned with BLOCKCHAIN STATUS):

![Wide status with connected peers](https://github.com/user-attachments/assets/718841f1-9e69-4664-91ab-ca641541cb62)

Peer list scrolled (`6-10/10`):

![Status with peers scrolled](https://github.com/user-attachments/assets/bb48514a-f08f-41b2-b694-89ebc49d3439)

Narrow window — peers drop below the 2×2:

![Narrow status layout](https://github.com/user-attachments/assets/1ef68144-2cb1-4e48-ae29-7b909795bcf7)

Command menu (`M` / Enter):

![Command menu](https://github.com/user-attachments/assets/2d0df3a0-8d27-491c-a671-7a56eba0f9e1)

Plugin commands:

![Plugin commands](https://github.com/user-attachments/assets/024d4351-60e0-42c2-8beb-edef82f15095)

Please wait while a command runs:

![Please wait](https://github.com/user-attachments/assets/27783c3c-50bb-4d84-b9b1-44e674610ed9)

Command output popup — **Rerun command** / **Close**:

![plugins output](https://github.com/user-attachments/assets/4152caec-5700-4bb4-aa52-81dcac4b5d57)

![log block 1 output](https://github.com/user-attachments/assets/04a5c975-d90a-4b02-98f4-80a789579c1b)

Menu command parameters:

![Command parameters](https://github.com/user-attachments/assets/9bf3ba91-7177-4e4f-a236-1ee1d2550cdc)

Command line (`C`) — same `neo>` prompt as neo-cli:

![Command line](https://github.com/user-attachments/assets/b2295c00-e825-49df-82ac-e74083e629d7)
