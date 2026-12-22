namespace MyApp

open System
open System.IO
open Axial
open Axial.Configuration
open Axial.FileSystem

/// Checks the shipped binary end to end without a window: `myapp --self-test`. Unit tests run on the JIT;
/// this runs the paths that only fail under NativeAOT and trimming inside the published executable.
/// Add a check whenever a feature leans on reflection, globalization or a native library.
module SelfTest =
    type Check = { Name: string; Passed: bool; Detail: string }

    let private check name passed detail = { Name = name; Passed = passed; Detail = detail }

    let private checks (root: string) : Flow<PlatformEnv, string, Check list> =
        flow {
            let! entries = Folder.list root |> Flow.mapError _.ToString()
            let filtered = entries |> List.filter (Folder.matches "NOTE")

            let settings = { Settings.defaults with DarkTheme = false; LastFilter = "notes" }
            let roundTrip = Settings.parse (Settings.serialize settings)

            // A fixed environment, so the check covers the conversion and lookup and not this machine's variables.
            let! environment =
                Config.loadData [ ConfigSource.environmentOf None [ "XDG_CONFIG_HOME", "config" ] ]
                |> Flow.mapError (List.map ConfigError.describe >> String.concat "; ")

            let settingsFolder = PlatformEnv.settingsFolder environment

            // Run the same request handler used by the debounced runtime pipeline.
            let! event = Runtime.answer { Id = 1; Folder = root; Filter = "readme" } |> Flow.widenError

            let piped =
                match event with
                | Listed(1, [ entry ]) -> Some entry.Name
                | _ -> None

            return
                [ check "folder lists through IFileSystem" (entries.Length = 3) $"{string entries.Length} entries"
                  check "filter matches case-insensitively" (filtered.Length = 1) $"{string filtered.Length} match"
                  check "settings round-trip through the Reified codec" (roundTrip = Ok settings) (match roundTrip with Ok _ -> "ok" | Error message -> message)
                  check "environment variables name the settings folder" (settingsFolder = Path.Combine("config", "MyApp")) settingsFolder
                  check "pipeline answers a request" (piped = Some "README.md") (piped |> Option.defaultValue "no answer") ]
        }
        |> Flow.scoped

    let run (env: PlatformEnv) : Flow<PlatformEnv, string, Check list> =
        flow {
            let root = Path.Combine(env.FileSystem.GetTempPath(), "myapp-self-test-" + env.FileSystem.GetRandomFileName())

            let prepare =
                flow {
                    do! FileSystem.createDirectory (Path.Combine(root, "data"))
                    do! FileSystem.writeAllText (Path.Combine(root, "notes.txt")) "hello"
                    do! FileSystem.writeAllText (Path.Combine(root, "README.md")) "# readme"
                }
                |> Flow.mapError FileSystemError.describe

            return!
                prepare
                |> Flow.bind (fun () -> checks root)
                |> Flow.recover (fun error -> Flow.succeed [ check "self-test ran" false error ])
                // However the checks end, the folder goes.
                |> Flow.ensuring (FileSystem.deleteDirectory root true |> Flow.fold id ignore)
        }

    let render (results: Check list) =
        let lines = results |> List.map (fun result -> (if result.Passed then "PASS  " else "FAIL  ") + result.Name + "  (" + result.Detail + ")")
        let passed = results |> List.filter _.Passed |> List.length
        String.Join(Environment.NewLine, lines @ [ $"{string passed}/{string results.Length} checks passed" ])
