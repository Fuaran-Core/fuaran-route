// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The repository's root and its corpus, read as library values.
module Fuaran.Route.Tests.Corpus

open System
open System.IO
open System.Text.Json
open Fuaran.Route

let repoRoot: string =
    let rec above (dir: DirectoryInfo) =
        if isNull dir then
            failwith "no Fuaran.Route.slnx above the test binaries"
        elif File.Exists(Path.Combine(dir.FullName, "Fuaran.Route.slnx")) then
            dir.FullName
        else
            above dir.Parent

    above (DirectoryInfo AppContext.BaseDirectory)

let private text (name: string) (e: JsonElement) : string = e.GetProperty(name).GetString()

let private items (name: string) (e: JsonElement) : JsonElement list =
    List.ofSeq (e.GetProperty(name).EnumerateArray())

let private tryProperty (name: string) (e: JsonElement) : JsonElement option =
    match e.TryGetProperty name with
    | true, value -> Some value
    | _ -> None

let private segment (e: JsonElement) : Segment =
    match tryProperty "literal" e, tryProperty "trailing" e with
    | Some literal, _ -> Segment.Literal(literal.GetString())
    | _, Some trailing -> Segment.Trailing(trailing.GetString())
    | _ ->
        let reads =
            match text "reads" e with
            | "text" -> Capture.Text
            | "integer" -> Capture.Integer
            | "identifier" -> Capture.Identifier
            | other -> failwithf "no capture type %s" other

        Segment.Capture(text "before" e, text "name" e, reads, text "after" e)

let private segments (e: JsonElement) : Pattern =
    e.EnumerateArray() |> Seq.map segment |> List.ofSeq

/// A pattern in the corpus is its text form, or, where the text form cannot say it, its segments.
let private pattern (e: JsonElement) : Pattern =
    if e.ValueKind = JsonValueKind.Array then
        segments e
    else
        match Pattern.read (e.GetString()) with
        | Ok value -> value
        | Error why -> failwithf "the corpus's pattern %s does not read: %A" (e.GetString()) why

let private limits: Limits = {
    BodyBytes = 0UL
    Flood = None
    TimeMilliseconds = 1000u
}

let private exposure: Exposure = {
    SchemaVersions = []
    DevelopmentOnly = false
}

let row (kind: Kind) (requirement: Requirement<'requirement>) : Row<'requirement> = {
    Kind = kind
    Requirement = requirement
    Limits = limits
    Exposure = exposure
}

let private readRow (e: JsonElement) : Row<string> =
    let kind =
        match text "kind" e with
        | "fallback" -> Kind.Fallback
        | name ->
            let matching = {
                Methods =
                    items "methods" e
                    |> List.map (_.GetString() >> Method.read >> Option.get)
                    |> Set.ofList
                Pattern = pattern (e.GetProperty "pattern")
            }

            match name with
            | "contract" -> Kind.Contract matching
            | "session" -> Kind.Session matching
            | "page" -> Kind.Page matching
            | "asset" -> Kind.Asset matching
            | "inbound" -> Kind.Inbound matching
            | "raw" -> Kind.Raw matching
            | other -> failwithf "no kind %s" other

    let requirement = e.GetProperty "requirement"

    row
        kind
        (match tryProperty "public" requirement with
         | Some reason -> Requirement.Public(reason.GetString())
         | None -> Requirement.Required(text "required" requirement))

let private surface (e: JsonElement) : Surface<string> = {
    Rows = items "rows" e |> List.map readRow
    ReservedPrefixes = items "reserved" e |> List.map pattern
}

let private vectors (file: string) : JsonElement list =
    use document =
        JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, "corpus", file)))

    // Cloned, so an element outlives the document it was read from.
    document.RootElement.GetProperty("vectors").EnumerateArray()
    |> Seq.map _.Clone()
    |> List.ofSeq

type PatternVector = {
    Text: string
    Expected: Result<Pattern, NotAPattern>
}

let private patternDefect (name: string) (at: unit -> int) : PatternDefect =
    match name with
    | "noSegment" -> PatternDefect.NoSegment
    | "notPathText" -> PatternDefect.NotPathText(at ())
    | "afterTrailing" -> PatternDefect.AfterTrailing(at ())
    | "badName" -> PatternDefect.BadName(at ())
    | "repeatedName" -> PatternDefect.RepeatedName(at ())
    | other -> failwithf "no pattern defect %s" other

let patterns: Lazy<PatternVector list> =
    lazy
        (vectors "patterns.json"
         |> List.map (fun e -> {
             Text = text "text" e
             Expected =
                 match tryProperty "pattern" e with
                 | Some read -> Ok(segments read)
                 | None ->
                     let refused = e.GetProperty "refused"

                     let at () =
                         refused.GetProperty("segment").GetInt32()

                     Error(
                         match text "reason" refused with
                         | "notRooted" -> NotAPattern.NotRooted
                         | "unmatchedBrace" -> NotAPattern.UnmatchedBrace(at ())
                         | "notACapture" -> NotAPattern.NotACapture(at ())
                         | "secondCapture" -> NotAPattern.SecondCapture(at ())
                         | "textAroundTrailing" -> NotAPattern.TextAroundTrailing(at ())
                         | defect -> NotAPattern.Defect(patternDefect defect at)
                     )
         }))

type RequestVector = {
    Name: string
    Surface: Surface<string>
    /// Each request, with the position of the row that answers it.
    Requests: (Request * int option) list
}

let requests: Lazy<RequestVector list> =
    lazy
        (vectors "requests.json"
         |> List.map (fun e -> {
             Name = text "name" e
             Surface = surface (e.GetProperty "surface")
             Requests =
                 items "requests" e
                 |> List.map (fun r ->
                     let row = r.GetProperty "row"

                     {
                         Method = text "method" r
                         Path = text "path" r
                     },
                     if row.ValueKind = JsonValueKind.Null then
                         None
                     else
                         Some(row.GetInt32()))
         }))

type RefusalVector = {
    Name: string
    RawRows: RawRows
    Surface: Surface<string>
    Refusals: Refusal list
}

let private refusal (e: JsonElement) : Refusal =
    let int (name: string) = e.GetProperty(name).GetInt32()
    let at () = int "segment"

    match text "refusal" e with
    | "pattern" -> Refusal.Pattern(int "row", patternDefect (text "defect" e) at)
    | "noMethod" -> Refusal.NoMethod(int "row")
    | "noReason" -> Refusal.NoReason(int "row")
    | "rawRow" -> Refusal.RawRow(int "row")
    | "overlap" ->
        Refusal.Overlap(
            int "row",
            int "other",
            {
                Method = text "method" e
                Path = text "path" e
            }
        )
    | "secondFallback" -> Refusal.SecondFallback(int "row", int "other")
    | "prefix" ->
        Refusal.Prefix(
            int "prefix",
            match text "defect" e with
            | "noSegment" -> PrefixDefect.NoSegment
            | "notLiteral" -> PrefixDefect.NotLiteral(at ())
            | "emptySegment" -> PrefixDefect.EmptySegment(at ())
            | "notPathText" -> PrefixDefect.NotPathText(at ())
            | other -> failwithf "no prefix defect %s" other
        )
    | "repeatedPrefix" -> Refusal.RepeatedPrefix(int "prefix", int "other")
    | other -> failwithf "no refusal %s" other

let refusals: Lazy<RefusalVector list> =
    lazy
        (vectors "refusals.json"
         |> List.map (fun e -> {
             Name = text "name" e
             RawRows =
                 match text "rawRows" e with
                 | "allowed" -> RawRows.Allowed
                 | "refused" -> RawRows.Refused
                 | other -> failwithf "no raw-row condition %s" other
             Surface = surface (e.GetProperty "surface")
             Refusals = items "refusals" e |> List.map refusal
         }))
