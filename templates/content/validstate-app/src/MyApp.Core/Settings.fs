namespace MyApp

open System.IO
open Axial
open Axial.FileSystem
open Reified
open Reified.ConstraintDSL
open Reified.SchemaDSL

/// What the app remembers between runs. The schema is the one declaration of its shape: it validates the
/// file on load (a person can edit it) and writes it back through a compiled, reflection-free codec.
type Settings =
    { DarkTheme: bool
      LastFilter: string }

module Settings =
    let defaults = { DarkTheme = true; LastFilter = "" }

    let schema =
        schema<Settings> {
            field _.DarkTheme
            field _.LastFilter { constrain (maxLength 200) }
            construct (fun darkTheme lastFilter -> { DarkTheme = darkTheme; LastFilter = lastFilter })
        }

    let private codec = Json.compile schema

    let serialize (settings: Settings) = Json.serializeIndented codec settings

    /// Parses settings text. Malformed JSON and schema violations come back as data, never as exceptions.
    let parse (text: string) : Result<Settings, string> =
        Schema.parseJson schema text |> Result.mapError SchemaErrors.toString

    let private path (folder: string) = Path.Combine(folder, "settings.json")

    /// Loads settings, falling back to the defaults when the file is missing or invalid.
    let load (folder: string) : Flow<'env, Never, Settings> when 'env :> IHasFileSystem =
        FileSystem.readAllText (path folder)
        |> Flow.fold (parse >> Result.defaultValue defaults) (fun _ -> defaults)

    let save (folder: string) (settings: Settings) : Flow<'env, FileSystemError, unit> when 'env :> IHasFileSystem =
        flow {
            do! FileSystem.createDirectory folder
            do! Files.writeAllTextAtomic (path folder) (serialize settings)
        }
