# Axial reference

Checked against Axial 0.19.0, Reified.Schema 0.14.0 and Elmish 5. The code in this file is compiled against those packages in CI; a block marked `fragment` is not.

## Contents

Project setup · Configuration · Services · Sockets and streams · Streams of values · Long-lived services · Cache · Elmish · Tests · Upgrading

## Project setup

Packages: `Axial`, and as needed `Axial.FileSystem`, `Axial.Configuration`, `Axial.Process`, `Axial.HttpClient`, `Axial.Network`, `Axial.Console`, `Axial.ElmishFlows`, `Axial.Hosting`. Add `Axial.Guardrails` with `PrivateAssets="all"` to every project; each package you reference turns its own rules on. Then:

```sh
dotnet new tool-manifest
dotnet tool install Axial.Tool
dotnet axial init --ci github      # or gitlab, bitbucket, other
```

Commit the three `Axial.Guardrails.*` files, and set the roles in the toml. Run the Full build in CI.

## Configuration

`Axial.Configuration` reads environment variables, JSON files and arguments. Describe the shape with a Reified schema, load it once at startup, and pass the plain value on. Later sources win.

```fsharp
type ServerSettings = { Host: string; Port: int }

let serverSchema =
    schema<ServerSettings> {
        field _.Host { constrain present }
        field _.Port { constrain (Constraint.between 1 65535) }
        construct (fun host port -> { Host = host; Port = port })
    }

/// MYAPP_HOST=db sets Host. In a nested model, `__` separates the levels.
let loadServer (arguments: string list) : Flow<'env, ConfigError list, ServerSettings> when 'env :> IHasFileSystem =
    Config.load serverSchema [
        ConfigSource.optionalJsonFile "settings.json"
        ConfigSource.environment (Some "MYAPP")
        ConfigSource.commandLine arguments
    ]

let describeErrors (errors: ConfigError list) = errors |> List.map ConfigError.describe |> String.concat "\n"
```

For one unprefixed variable such as `HOME`, load the environment as data and look it up:

```fsharp
let homeFolder: Flow<unit, ConfigError list, string option> =
    Config.loadData [ ConfigSource.environment None ]
    |> Flow.map (fun variables -> Config.tryFind "HOME" variables |> Result.defaultValue None)
```

**Only the host reads environment variables.** It loads them once into a configuration, a record with a type for each setting, and hands every part the settings that part needs. Nothing else knows a variable's name. A variable read deep in the code is an input that no signature shows, a test can only set it for the whole process, and a missing or wrong value shows up late, in the middle of the work.

```fsharp fragment
// Wrong: the code that sends mail reads the variable itself.
let send mail = flow {
    let host = Environment.GetEnvironmentVariable "MYAPP_MAIL_HOST"
    ...
}

// Wrong too: a map or an IEnvironmentVariables service still spreads names and unchecked text.
let send (variables: Map<string, string>) mail = ...

// Right: the host loads the configuration, and this takes its part of it.
let send (settings: MailSettings) mail = ...
```

A few simple settings need no schema: a plain record that the host fills in is enough. A test makes the record itself, and only the test of the loading needs variables. A child process gets its variables from the code that starts it.

Tests of the loading supply variables with `ConfigSource.environmentOf (Some "MYAPP") [ "MYAPP_HOST", "db" ]`. `Config.loadData` gives an `IConfig`; put it on the environment through `IHasConfig` only if code really looks settings up while it runs (`Config.required`, `Config.optional`, `Config.section`).

## Services

Keep the interface to what needs the platform or shared state, and build the rest in the module, so that a fake has little to implement:

```fsharp
type IArchives =
    abstract Entries: archive: string -> Flow<unit, ArchiveError, string list>
    abstract Read: archive: string * entry: string -> Flow<unit, ArchiveError, string>

type IHasArchives =
    abstract Archives: IArchives

[<RequireQualifiedAccess>]
module Archives =
    let service<'env, 'error when 'env :> IHasArchives> : Flow<'env, 'error, IArchives> =
        Flow.envWith (fun (env: 'env) -> env.Archives)

    let entries (archive: string) : Flow<'env, ArchiveError, string list> when 'env :> IHasArchives =
        flow {
            let! archives = service
            return! archives.Entries archive |> Flow.localEnv ignore
        }
```

Members take `unit` as their environment: the live implementation captures its dependencies when it is made, and `Flow.localEnv ignore` fits a member to any caller. A constraint names application authority only. There is no clock to ask for: `Clock.now` works in any flow.

## Sockets and streams

`Axial.Network` connects over TCP (`Network.tcp`) and between programs on one computer (`Network.local`). Do not write your own `TcpClient` or named pipe code. A connection closes with its scope. `Framing` says where a message ends (`Framing.line`, `Framing.lengthPrefixed`, `Framing.header`, `Framing.until`, `Framing.exactly`); read with `Network.readFrame` and write with `Network.writeFrame`. It has no TLS and no UDP.

A `FlowSemaphore` gives one caller at a time a turn. After any failure, timeout or stop the connection is closed, because half an answer may still be on its way and must not be read as the next one.

```fsharp
type Device(connection: Connection, turn: FlowSemaphore) =
    member _.Ask(request: byte array, replyLength: int) : Flow<unit, DeviceError, byte array> =
        flow {
            do! Network.send request connection

            match! Network.receiveExactly replyLength connection with
            | Some reply -> return reply
            | None -> return! Flow.fail (NetworkError.ConnectionLost "the device closed the connection")
        }
        |> Flow.mapError (fun error -> ConnectionLost(error.ToString()))
        |> Flow.timeout (TimeSpan.FromSeconds 5.0) NoReply
        |> Flow.onExit (function
            | Exit.Success _ -> Flow.succeed ()
            | Exit.Failure _ -> Network.close connection)
        |> Semaphore.withPermit turn

/// Open until the scope closes. After a failed question, connect again in a new scope.
let connectDevice (host: string) (port: int) : Flow<'env, DeviceError, Device> when 'env :> IHasNetwork =
    flow {
        let! connection =
            Network.connect (Network.tcp host port)
            |> Flow.mapError (fun error -> ConnectionLost(error.ToString()))
            |> Flow.timeout (TimeSpan.FromSeconds 5.0) NoReply

        let! turn = Semaphore.make 1
        return Device(connection, turn)
    }
```

The timeout is inside the permit, so waiting for a turn does not use up the time for the reply. A command that changes something in the world also needs `finishOnceBegun` (SKILL.md, Stopping and cleanup): here a stop cancels the write and the read. In a test, `TestNetwork` connects both ends in memory.

## Streams of values

Use a `FlowStream` for a sequence over time (a tree walk, lines, search results, file changes) in place of a callback and a counter. It gives back-pressure, early stop and cleanup.

```fsharp
let search (term: string) (root: string) : FlowStream<'env, FileSystemError, string * string> when 'env :> IHasFileSystem =
    Files.walk (fun folder -> not (folder.EndsWith ".git")) root
    |> FlowStream.filter (fun entry -> entry.Kind = FileSystemEntryKind.File)
    |> FlowStream.mapFlowPar (Parallelism.bounded 4) (fun entry ->
        Files.lines entry.FullPath
        |> FlowStream.filter (fun line -> line.Contains term)
        |> FlowStream.take 100
        |> FlowStream.runCollect
        |> Flow.map (List.map (fun line -> entry.FullPath, line)))
    |> FlowStream.collect FlowStream.fromSeq
    |> FlowStream.take 1000 // ends the walk and the files still being read
```

- `Files.walk`, `Files.lines`, `Files.reader` and `Files.watch` exist: do not write your own. `Files.watch` fails when its buffer overflows; rescan and watch again.
- `mapFlowPar` emits in completion order. Carry an index (`FlowStream.indexed`) if order matters.
- `debounce` then `switchMapFlow` is search as you type. `groupedWithin` batches for a UI. `throttle` limits bursts. `runTryHead` stops at the first value.
- `FlowStream.using resource build` holds a resource for as long as the stream is read. `FlowStream.unfoldFlow` and `FlowStream.repeatFlow` build a stream from a flow. `FlowStream.fromCallback` bridges an event.

## Long-lived services

A queue from `Queue.makeScoped`, a `Hub`, a `Cache` and a forked fiber belong to the scope they were made in, and a `Flow.run` closes its scope when it returns. Build them in a `Layer` that an application root keeps open:

```fsharp
type SearchEnv =
    { Files: IFileSystem
      Requests: Queue<string> }

    interface IHasFileSystem with
        member this.FileSystem = this.Files

let searchLayer: Layer<IFileSystem, Never, SearchEnv> =
    Layer.fromFlow (
        flow {
            let! files = Flow.env
            let! requests = Queue.sliding 1
            return { Files = files; Requests = requests }
        }
    )
```

A program without a UI runs with `App.run`, or `App.start` when a host owns stopping. With Elmish use `ElmishRuntime.startLayer`, below. `Queue.tryOffer` puts a value in from UI code or a callback without waiting.

## Cache

`Cache.make lookup` keeps successes, not failures, and callers asking for the same key share one lookup. `Cache.makeBounded capacity lookup` drops the least recently used; `Cache.makeBoundedWithExpiry capacity timeToLive lookup` also expires entries. Creating a cache needs nothing from the environment; expiry reads the runtime clock. For a lookup that needs the cache itself (an archive inside an archive) use `Cache.makeRec`; a key that looks itself up deadlocks. A caller that is stopped stops waiting; the shared lookup goes on for the others.

```fsharp
let readTwice: Flow<SearchEnv, FileSystemError, string> =
    flow {
        let! texts = Cache.makeBounded 100 (fun (path: string) -> FileSystem.readAllText path)
        let! first = Cache.get "notes.txt" texts
        let! again = Cache.get "notes.txt" texts // no second read
        return first + again
    }
```

## Elmish

`Axial.ElmishFlows` runs flows as commands and streams as subscriptions, and posts every result to the UI thread. Make one `ElmishRuntime` per program:

```fsharp
let startRuntime (files: IFileSystem) (post: (unit -> unit) -> unit) =
    ElmishRuntime.startLayer
        { Post = post
          OnDefect = fun defect -> post (fun () -> raise (InvalidOperationException defect.Rendered))
          HistoryCapacity = 32
          Clock = None // the system clock
          LogSink = None } // the default log
        searchLayer
        files

let load (runtime: ElmishRuntime<SearchEnv>) : Cmd<Msg> =
    Cmd.OfFlow.either "load" runtime (FileSystem.readAllText "notes.txt") Loaded LoadFailed

let subscriptions (runtime: ElmishRuntime<SearchEnv>) (_: Model) : Sub<Msg> =
    let requests =
        FlowStream.fromDequeue runtime.Environment.Requests
        |> FlowStream.debounce (TimeSpan.FromMilliseconds 200.0)
        |> FlowStream.map Searched

    Sub.OfFlowStream.subscribe [ "requests" ] runtime requests Never.absurd
```

- Newest wins: `Cmd.OfFlow.Latest.either`. No message on success: `Cmd.OfFlow.attempt`; none at all, for a flow that cannot fail: `Cmd.OfFlow.start`.
- A stream that lives as long as the program is a subscription, not a command that never ends.
- `Post` belongs in the options, never in the environment or the model.
- Wait for `startLayer` before showing the first frame. If the program is told to exit while it starts, its owner must still stop the runtime when it appears.
- On exit await `runtime.Stop()` with the event loop running. Do not call `StopAndWait` on the UI thread: a finalizer that needs that thread would wait for ever. Never cancel an operating-system shutdown.

## Tests

```fsharp
let waitsBetweenAttempts () =
    let platform = TestPlatform.create ()
    let environment = FileSystem.test ()

    let scenario =
        flow {
            let! fiber = Flow.fork (Flow.sleep (TimeSpan.FromHours 1.0) |> Flow.bind (fun () -> Log.info "slept"))
            do! TestClock.awaitSleepers 1 // the fact, not a guess at how long it takes
            do! TestClock.advance (TimeSpan.FromHours 1.0)
            do! Fiber.join fiber
        }

    Flow.runTestWith platform environment scenario |> Exit.getOrThrow
    platform.Log.Entries |> Seq.map _.Message |> List.ofSeq

let stoppingStillCleansUp (work: Deferred<Never, unit> -> Flow<unit, StepError, unit>) (cleanedUp: Ref<bool>) =
    flow {
        let! begun = Deferred.make ()
        let! fiber = Flow.fork (work begun)
        do! Deferred.await begun |> Flow.widenError // stop it in the middle, not before it starts
        let! exit = Fiber.interrupt fiber
        let! clean = Ref.get cleanedUp
        return exit, clean
    }
```

- For anything that must clean up, write the second test, and assert both that the exit is an interruption (`Cause.isInterrupted`) and that the cleanup ran to its end.
- `Flow.runTest environment flow` installs a test clock, log, random and GUID. Time moves only when the test moves it. `TestClock.driveUntilDone fiber` advances it as often as needed.
- Fakes: `FileSystem.test ()`, `Console.test ()`, `Process.test ()`, `ConfigSource.environmentOf`, `ElmishRuntime.test`.
- Run file code against `FileSystem.live` in a temporary folder as well.

## Upgrading

What an older project or an older answer still says, and what replaced it:

| Gone or changed | Now |
| --- | --- |
| package `Axial.PlatformService` (0.12) | `Axial` for clock, random, GUID and log; `Axial.Configuration` for environment variables |
| `IHasClock`, `IHasRandom`, `IHasGuid`, `IHasLog` (0.12) | Remove them from the environment; use `Flow.withClock` and its siblings to replace a runtime service |
| `IEnvironmentVariables`, `EnvironmentVariables.*` (0.12) | `ConfigSource.environment`, `Config.load` |
| `open Axial.Layers`, `open Axial.Files` (0.12) | `open Axial`, `open Axial.FileSystem` |
| `ILog` (0.12) | `ILogSink`, `Log.info`, `Flow.withLogSink` |
| `Fiber.await` (0.12) | `Fiber.awaitExit` |
| `AxialGuardrailsSeverity` (0.12; now fails the build) | Delete it; levels are per role in the toml |
| `Flow.fold` with handlers that return flows (0.15) | `Flow.foldFlow`; the old call can compile and do nothing |
| `Flow.foldCause` (0.15) | `Flow.foldCauseFlow`, `Flow.exit` |
| `ElmishRuntimeOptions` with three fields | Add `Clock` and `LogSink` |
| allowances by number, or for a whole file (0.16) | By name for one call, or a claim (guardrails.md) |
| own `TcpClient`, `Socket` or named pipe code, reported since 0.19 | `Axial.Network` |
| own implementation of `IFileSystem` (0.19) | Add `CreateTemporaryDirectory` and `CopyPermissions` |
| `Flow.zipPar` for two independent steps | `and!` in `flow { }` (new in 0.18) |
