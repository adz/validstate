// Service records for the app: what it may touch, and values loaded once at startup. The clock, random numbers, GUIDs
// and logging are not here; Axial's runtime supplies them (`Clock.now`, `Log.info`) and tests replace them there.
namespace MyApp

open System.IO
open Axial
open Axial.FileSystem
open Axial.Configuration

/// Ask the runtime to list a folder through a filter. Only the newest request matters.
type ListRequest =
    { Id: int
      Folder: string
      Filter: string }

/// What the listing pipeline reports, tagged with the request it answers.
type ListingEvent =
    | Listed of id: int * entries: FileEntry list
    | ListingFailed of id: int * message: string

/// What the runtime starts from.
type PlatformEnv =
    { FileSystem: IFileSystem
      SettingsFolder: string }

    interface IHasFileSystem with
        member this.FileSystem = this.FileSystem

module PlatformEnv =
    /// The settings folder named by the usual environment variables: the first that is set wins.
    let settingsFolder (environment: IConfig) : string =
        let variable name =
            match Config.tryFind name environment with
            | Ok value -> value
            | Error _ -> None

        variable "APPDATA"
        |> Option.orElseWith (fun () -> variable "XDG_CONFIG_HOME")
        |> Option.orElseWith (fun () -> variable "HOME" |> Option.map (fun home -> Path.Combine(home, ".config")))
        |> Option.defaultValue "."
        |> fun folder -> Path.Combine(folder, "MyApp")

    /// Reads the environment variables once. This is the one place that names the live platform services.
    let live () : PlatformEnv =
        let environment = Config.loadData [ ConfigSource.environment None ] |> Flow.run () |> Exit.getOrThrow

        { FileSystem = FileSystem.live
          SettingsFolder = settingsFolder environment }

/// Everything the Elmish program's effects run against. The request queue lives in the runtime's root scope.
type AppEnv =
    { FileSystem: IFileSystem
      SettingsFolder: string
      Requests: Queue<ListRequest> }

    interface IHasFileSystem with
        member this.FileSystem = this.FileSystem
