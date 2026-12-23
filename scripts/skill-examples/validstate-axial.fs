// What the examples in skills/validstate-axial take for granted.
open Axial
open Axial.Configuration
open Axial.Console
open Axial.ElmishFlows
open Axial.FileSystem
open Axial.HttpClient
open Axial.Network
open Axial.Process
open Axial.State
open Elmish
open Reified
open Reified.ConstraintDSL
open Reified.SchemaDSL

type StepError =
    | Refused of string
    | SwitchOffTimedOut
    | WriteTimedOut
    override this.ToString() =
        match this with
        | Refused reason -> reason
        | SwitchOffTimedOut -> "switching off took too long"
        | WriteTimedOut -> "the write took too long"

type StepOutcome =
    | Done
    | NotDone of string

type EndReason = | ClosedByUser | TooSlow

type Settings = { Folder: string }

type ArchiveError = | NotAnArchive of string

type DeviceError =
    | ConnectionLost of string
    | NoReply

type Model = { Text: string }

type Msg =
    | Loaded of string
    | LoadFailed of FileSystemError
    | Searched of string
