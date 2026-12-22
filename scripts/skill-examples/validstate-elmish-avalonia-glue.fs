// What the examples in skills/validstate-elmish-avalonia-glue take for granted.
open System.Windows.Input
open Avalonia.Threading
open Axial.ElmishFlows
open Elmish
open Elmish.Glue.Core

type Query = { Text: string }
type Search = { Query: Query }
type Model = { Search: Search }
type Msg = SearchTextChanged of string

module Shape =
    let searchStatus (model: Model) = model.Search.Query.Text

let env = ()
let init () () : Model * Cmd<Msg> = { Search = { Query = { Text = "" } } }, Cmd.none
let update () (SearchTextChanged text) (_: Model) : Model * Cmd<Msg> = { Search = { Query = { Text = text } } }, Cmd.none
