// What the examples in skills/validstate-reified take for granted.
open Reified
open Reified.ConstraintDSL
open Reified.SchemaDSL
open Reified.Refinements
open Reified.Schema.Testing

type SearchQuery = { Text: string; IsRegex: bool }

let regexError (query: SearchQuery) : string option =
    if query.IsRegex then
        try
            System.Text.RegularExpressions.Regex query.Text |> ignore
            None
        with :? ArgumentException as error ->
            Some error.Message
    else
        None

let finderFor (query: SearchQuery) : string -> struct (int * int) list = fun _ -> []
