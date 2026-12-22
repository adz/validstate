# MyApp

A desktop app in F# on [Avalonia](https://avaloniaui.net) and [ShadUI](https://github.com/accntech/shad-ui), built with the validstate libraries:

- [Elmish](https://elmish.github.io/elmish/) holds all state, connected to Avalonia by [Elmish.Avalonia.Glue](https://github.com/adz/Elmish.Avalonia.Glue) with F# viewmodels.
- [Axial](https://github.com/adz/Axial) runs every effect. [Axial.Guardrails](https://adz.github.io/Axial/) points at file, clock, environment and task calls that go round it.
- [Reified](https://github.com/adz/Reified) declares the settings file once, for validation and its JSON codec.

It starts as a small working example: a window that lists the current folder, with a filter as you type. Replace the example with your app and keep the structure.

## Layout

| Path | What it holds |
| --- | --- |
| `src/MyApp.Core` | Everything testable without a window. `Folder.fs` lists through Axial's file service. `Settings.fs` is the Reified schema. `Runtime.fs` is the Axial root that owns the request queue and defines the debounced latest-wins listing stream. `App.fs` is the Elmish model, messages, update and the program-lifetime stream subscription. `SelfTest.fs` holds the NativeAOT checks. |
| `src/MyApp` | The Avalonia app. `ViewModels.fs` holds the F# viewmodels, `Shell.fs` connects Elmish to the window, and `Views/` holds the AXAML. |
| `tests/MyApp.Tests` | Behaviour and real-I/O tests, plus a headless scenario that types into the real window. |
| `.github/workflows` | CI on every push and pull request. A `vX.Y.Z` tag builds NativeAOT releases for Windows, Linux and macOS. |

## Run, test, publish

```sh
dotnet run --project src/MyApp            # lists the current folder; pass another folder as an argument
dotnet test --project tests/MyApp.Tests
dotnet build MyApp.slnx -p:AxialGuardrailsMode=Full   # every Guardrails rule; run it before a change is done
bash scripts/publish.sh                   # NativeAOT for this machine, into artifacts/publish/myapp
artifacts/publish/myapp/myapp --self-test
```

On Linux, NativeAOT needs `clang` and `zlib1g-dev`, and the headless tests need `libfontconfig1`. On Windows it needs the MSVC build tools, which the publish script finds through `vswhere`.

## Guardrails policy

`Axial.Guardrails.toml` gives each project its role. `src/MyApp` is the host, where raw effect calls are allowed; `src/MyApp/DesktopLifecycle.fs` also claims `concurrency`, because it joins Avalonia's synchronous events to tasks.

`Axial.Guardrails.lock` records what a person has reviewed. Until you have done that once for this project, builds warn that the policy changed. After your first commit:

```sh
dotnet tool restore
dotnet axial policy review --since HEAD   # read it: roles, claims and allowances
dotnet axial policy approve               # a person runs this, never an agent; then commit the lock
```

From then on `dotnet axial check --full` also passes, and is the stricter check for a release.

## Release

Commit and push, then `git tag v0.1.0 && git push origin v0.1.0`. The release workflow builds on each platform, runs every binary's `--self-test`, and publishes zips, tarballs, a Windows installer and checksums to a GitHub release. Release notes come from `dev-docs/releases/X.Y.Z.md` when that file exists.

## Rules this project keeps

- **Effects go through Axial.** An ordinary build only hints. The Full build, which CI runs, fails on a raw `File`, `DateTime.Now`, `Environment` or `Task.Run` call in `MyApp.Core`. The clock, random numbers and logging come from Axial's runtime, not from the environment record.
- **Background results reach Elmish through `Axial.ElmishFlows`.** Its runtime posts command and subscription results to the UI thread; dispatching from a worker thread corrupts Elmish's single-threaded loop.
- **The desktop host owns startup and shutdown races.** It stops a runtime that finishes provisioning after exit, bounds shutdown with an injected deadline, and never cancels an OS/session shutdown.
- **Error types override `ToString`**, so they render under NativeAOT.
- **Every AXAML binding is compiled** (`x:DataType`).

The [validstate skills](https://github.com/adz/validstate) teach an AI agent these rules and the libraries.
