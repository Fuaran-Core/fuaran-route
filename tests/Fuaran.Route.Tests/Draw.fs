// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Surfaces, requests and pattern texts drawn from a seed. The alphabet is small and the requests are drawn from
/// the patterns, because rows and requests drawn at large almost never meet.
module Fuaran.Route.Tests.Draw

open System
open Fuaran.Route

let private oneOf (rng: Random) (items: 'item list) : 'item = items.[rng.Next items.Length]

/// True once in `n`.
let private onceIn (rng: Random) (n: int) : bool = rng.Next n = 0

let private pieces = [
    "a"
    "b"
    "ab"
    "ba"
    "A"
    "aB"
    "1"
    "01"
    "-"
    "."
    "{"
    "}"
    "\u00e9"
    "\u212a"
    "k"
]

let private literal (rng: Random) =
    String.concat "" [
        for _ in 0 .. rng.Next 2 do
            oneOf rng pieces
    ]

let private names = [ "a"; "b"; "x1"; "_y" ]

let private segment (rng: Random) (at: int) =
    let name =
        if onceIn rng 60 then
            oneOf rng [ ""; "1"; "a-b" ]
        else
            names.[at % 4]

    let reads = oneOf rng [ Capture.Text; Capture.Integer; Capture.Identifier ]

    match rng.Next 10 with
    | 0
    | 1
    | 2 -> Segment.Literal(literal rng)
    | 3 ->
        Segment.Literal(
            oneOf
                rng
                (if onceIn rng 6 then
                     [ "a/b"; "?"; "#a" ]
                 else
                     [ ""; "a"; "k" ])
        )
    | 4
    | 5 -> Segment.Capture("", name, reads, "")
    | 6 -> Segment.Capture(literal rng, name, reads, "")
    | 7 -> Segment.Capture("", name, reads, literal rng)
    | 8 -> Segment.Capture(literal rng, name, reads, literal rng)
    | _ ->
        if onceIn rng 12 then
            Segment.Trailing name
        else
            Segment.Literal "a"

let pattern (rng: Random) : Pattern =
    if onceIn rng 80 then
        []
    else
        let segments = [
            for at in 0 .. rng.Next 3 do
                segment rng at
        ]

        if onceIn rng 5 then
            segments @ [ Segment.Trailing(if onceIn rng 10 then "a" else "rest") ]
        else
            segments

let private methods (rng: Random) =
    if onceIn rng 60 then
        Set.empty
    elif onceIn rng 4 then
        Set.ofList [ Method.Post; oneOf rng [ Method.Head; Method.Options; Method.Delete ] ]
    else
        Set.singleton Method.Get

let private row (rng: Random) (at: int) : Row<int> =
    let kind =
        if onceIn rng 7 then
            Kind.Fallback
        else
            let matching = {
                Methods = methods rng
                Pattern = pattern rng
            }

            matching
            |> oneOf rng [
                Kind.Contract
                Kind.Session
                Kind.Page
                Kind.Page
                Kind.Asset
                Kind.Asset
                Kind.Inbound
                Kind.Raw
            ]

    Corpus.row
        kind
        (if onceIn rng 12 then
             Requirement.Public(oneOf rng [ "the front page"; "the front page"; " "; "" ])
         else
             Requirement.Required at)

let private prefix (rng: Random) : Pattern =
    if onceIn rng 8 then
        pattern rng
    else
        [
            for _ in 0 .. rng.Next 2 do
                Segment.Literal(oneOf rng [ "a"; "A"; "k"; "ab" ])
        ]

let surface (rng: Random) : Surface<int> = {
    Rows = [
        for at in 0 .. rng.Next 5 - 1 do
            row rng at
    ]
    ReservedPrefixes = [
        for _ in 0 .. rng.Next 3 - 1 do
            prefix rng
    ]
}

let private flipCase (rng: Random) (text: string) =
    text
    |> String.map (fun c ->
        if onceIn rng 2 then c
        elif c >= 'a' && c <= 'z' then Char.ToUpperInvariant c
        elif c >= 'A' && c <= 'Z' then Char.ToLowerInvariant c
        else c)

/// What a capture might read, and now and then what it might not.
let private captured (rng: Random) (reads: Capture) =
    let right =
        match reads with
        | Capture.Integer -> [ "0"; "7"; "42" ]
        | Capture.Identifier -> [ "0"; "a"; "A-9"; "_b" ]
        | Capture.Text -> [ "0"; "ab"; "a.b"; "\u00e9"; "{" ]

    if onceIn rng 6 then
        oneOf rng [ ""; "a"; "."; "-1"; "9b" ]
    else
        oneOf rng right

let private segmentText (rng: Random) (segment: Segment) =
    match segment with
    | Segment.Literal text -> text
    | Segment.Trailing _ -> oneOf rng [ "0"; "a/b"; ""; "/"; "a/" ]
    | Segment.Capture(before, _, reads, after) ->
        let shared = min before.Length after.Length

        if
            onceIn rng 6
            && shared > 0
            && before.EndsWith(after.Substring(0, 1), StringComparison.Ordinal)
        then
            // The two texts sharing a character: the segment begins and ends as it should and is too short.
            before + after.Substring 1
        else
            before + captured rng reads + after

/// A request for a path the pattern matches or nearly does.
let private requestFor (rng: Random) (pattern: Pattern) (methods: Set<Method>) : Request =
    let path =
        pattern |> List.map (fun s -> "/" + segmentText rng s) |> String.concat ""

    let path = if onceIn rng 3 then flipCase rng path else path

    let path =
        match rng.Next 14 with
        | 0 -> path + "/"
        | 1 -> path + "?a=1"
        | 2 -> path + "/a"
        | 3 -> path + "b"
        | 4 -> if path.Length > 0 then path.Substring 1 else path
        | _ -> path

    let method =
        if onceIn rng 8 || methods.IsEmpty then
            oneOf rng [ "GET"; "POST"; "HEAD"; "get"; "TRACE" ]
        else
            Method.write (oneOf rng (Set.toList methods))

    { Method = method; Path = path }

/// Requests for each row of a surface and for each of its reserved prefixes, and one for none.
let requests (rng: Random) (surface: Surface<int>) : Request list = [
    for row in surface.Rows do
        match Kind.matching row.Kind with
        | Some matching ->
            for _ in 1..4 do
                requestFor rng matching.Pattern matching.Methods
        | None -> ()

    for prefix in surface.ReservedPrefixes do
        requestFor rng prefix (Set.singleton Method.Get)

        {
            Method = "GET"
            Path = Pattern.write prefix + oneOf rng [ "/zz"; "zz"; "/" ]
        }

    { Method = "GET"; Path = "/zz/top" }
]

/// A text that is a pattern's or nearly one.
let patternText (rng: Random) : string =
    let parts = [
        "/"
        "/"
        "/"
        "{x:text}"
        "{n:integer}"
        "{k:identifier}"
        "{*rest}"
        "{{"
        "}}"
        "{"
        "}"
        "a"
        "."
        ":"
        "*"
        "?"
        "x"
        "text"
        "{x:}"
        "{:text}"
    ]

    if onceIn rng 3 then
        Pattern.write (pattern rng)
    else
        (if onceIn rng 10 then "" else "/")
        + String.concat "" [
            for _ in 0 .. rng.Next 7 do
                oneOf rng parts
        ]

(* ---- decisions ---- *)

/// A drawn surface with the limits and the exposure of its rows drawn too, and more of its rows public.
let decidedSurface (rng: Random) : Surface<int> =
    let drawn = surface rng

    {
        drawn with
            Rows = [
                for row in drawn.Rows ->
                    {
                        row with
                            Requirement =
                                if onceIn rng 4 then
                                    Requirement.Public "open to all"
                                else
                                    row.Requirement
                            Limits = {
                                row.Limits with
                                    BodyBytes = oneOf rng [ 0UL; 0UL; 10UL ]
                                    Flood =
                                        oneOf rng [
                                            None
                                            Some {
                                                Requests = uint32 (rng.Next 5)
                                                WindowSeconds = 60u
                                            }
                                        ]
                            }
                            Exposure = {
                                row.Exposure with
                                    DevelopmentOnly = onceIn rng 5
                            }
                    }
            ]
    }

let headRules (rng: Random) : HeadRules =
    let limit () : HeaderLimit = {
        Fields = uint32 (rng.Next(2, 5))
        Characters = uint32 (rng.Next(18, 26))
    }

    {
        Hosts = if onceIn rng 20 then [] else [ "app.example"; "[::1]:80" ]
        Headers = {
            Api = limit ()
            Page = limit ()
            Asset = limit ()
            Inbound = limit ()
        }
        DevelopmentBuild = onceIn rng 3
    }

/// Texts a target is refused for, or nearly.
let private hostile = [
    "%2F"
    "%2f"
    "/../"
    "/./"
    "/%2E%2e/"
    "/.%2E"
    "\\"
    "%5C"
    "%5c"
    "\000"
    "%00"
    "%C0%AF"
    "%c1%81"
    "%E0%80%AF"
    "%F0%80%80%AF"
    "%F8%80%80%80%AF"
    "%FC%80%80%80%80%AF"
    "%"
    "%2"
    "%zz"
    "%252F"
    "%C2%80"
    "%E0%A0%80"
    "..."
    "%2E%2E%2E"
]

let private insert (rng: Random) (piece: string) (text: string) =
    text.Insert(rng.Next(0, text.Length + 1), piece)

/// A text with one of its ASCII characters percent-encoded.
let private escapeOne (rng: Random) (text: string) =
    match rng.Next(0, text.Length + 1) with
    | at when at < text.Length && text.[at] < '\128' && text.[at] <> '/' ->
        text.Remove(at, 1).Insert(at, sprintf "%%%02X" (int text.[at]))
    | _ -> text

let private header (rng: Random) : HeaderField =
    oneOf rng [
        {
            Field = "Content-Length"
            Content = "0"
        }
        {
            Field = "content-length"
            Content = "7"
        }
        {
            Field = "Content-Length"
            Content = ""
        }
        {
            Field = "Transfer-Encoding"
            Content = "chunked"
        }
        {
            Field = "Host"
            Content = "app.example"
        }
        { Field = "Accept"; Content = "*/*" }
        { Field = "Accept"; Content = "*/*" }
        {
            Field = "X"
            Content = String('x', rng.Next(12, 27))
        }
    ]

/// The requests drawn for a surface, as a server receives them.
let requestHeads (rng: Random) (surface: Surface<int>) : RequestHead list = [
    for request in requests rng surface do
        let path =
            match rng.Next 5 with
            | 0 -> insert rng (oneOf rng hostile) request.Path
            | 1 -> escapeOne rng request.Path
            | _ -> request.Path

        {
            Method = request.Method
            Target =
                if onceIn rng 6 then
                    path + "?" + oneOf rng [ ""; "a=1&a=2"; "a=%2F..%5C"; "a=%00"; "a=%C0%AF"; "%" ]
                elif onceIn rng 40 then
                    "http://app.example" + path
                else
                    path
            Headers = [
                if not (onceIn rng 25) then
                    {
                        Field = oneOf rng [ "Host"; "host" ]
                        Content =
                            oneOf rng [ "app.example"; "APP.example"; "app.example"; "[::1]:80"; "app.example:80" ]
                    }

                for _ in 1 .. rng.Next 4 do
                    if onceIn rng 2 then
                        header rng
            ]
            UnannouncedBody = onceIn rng 25
        }
]

/// What the stages answer, drawn. A scope is drawn for each principal and row, so that a decision that narrowed for
/// another row, or admitted under another scope, is seen.
let stages (rng: Random) : Stages<string, int, int> =
    let identity =
        oneOf rng [
            Identity.Identified "ann"
            Identity.Identified "ann"
            Identity.Identified "bob"
            Identity.Anonymous
            Identity.Refused
        ]

    let isCrossSite = onceIn rng 4
    let salt = rng.Next 1000

    let admittance =
        oneOf rng [
            Admittance.Admitted
            Admittance.Admitted
            Admittance.NeedsApproval
            Admittance.Refused
        ]

    let isWithin = not (onceIn rng 4)

    {
        Identify = fun _ -> async.Return identity
        IsCrossSite = fun _ -> async.Return isCrossSite
        Narrow = fun principal row -> async.Return(hash (principal, row, salt))
        Admit = fun _ _ _ -> async.Return admittance
        IsWithinFloodLimit = fun _ _ _ _ -> async.Return isWithin
    }
