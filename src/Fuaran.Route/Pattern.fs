// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.Route

/// What a typed capture reads. Every integer is an identifier and every identifier is text.
[<RequireQualifiedAccess>]
type Capture =
    /// One or more characters of any kind.
    | Text
    /// One or more ASCII digits. A sign is not part of it.
    | Integer
    /// One or more ASCII letters, digits, `-` or `_`.
    | Identifier

/// One segment of a path pattern.
[<RequireQualifiedAccess>]
type Segment =
    /// Literal text.
    | Literal of text: string
    /// One typed capture, with the literal text before and after it; both are empty for a bare capture.
    | Capture of before: string * name: string * reads: Capture * after: string
    /// The rest of the path. It is the last segment, and has no literal text around it.
    | Trailing of name: string

/// A path pattern: its segments in order.
type Pattern = Segment list

/// What is wrong with a pattern. Each names the position of a segment, from 0.
[<RequireQualifiedAccess>]
type PatternDefect =
    /// The pattern has no segment.
    | NoSegment
    /// The segment's literal text holds `/`, `?` or `#`, which no segment of a path can hold.
    | NotPathText of segment: int
    /// The segment follows a trailing capture.
    | AfterTrailing of segment: int
    /// The capture's name is not an ASCII letter or `_` followed by letters, digits or `_`.
    | BadName of segment: int
    /// An earlier capture of the pattern has the same name.
    | RepeatedName of segment: int

/// Why a text is not a pattern. Each names the position of a segment, from 0.
[<RequireQualifiedAccess>]
type NotAPattern =
    /// The text does not begin with `/`.
    | NotRooted
    /// The segment holds a brace that is neither doubled nor part of a capture.
    | UnmatchedBrace of segment: int
    /// What stands between the braces does not begin with `*`, and is not a name, `:` and a type.
    | NotACapture of segment: int
    /// The segment holds a second capture.
    | SecondCapture of segment: int
    /// The segment has literal text around a trailing capture.
    | TextAroundTrailing of segment: int
    /// The text reads as segments that are not a pattern.
    | Defect of PatternDefect

/// The text form of a pattern, and what is wrong with a pattern built by hand.
[<RequireQualifiedAccess>]
module Pattern =

    /// Whether a segment of a path can hold this character: `/` divides segments, and `?` and `#` end a path.
    let internal isPathChar (c: char) : bool = c <> '/' && c <> '?' && c <> '#'

    let internal isPathText (text: string) : bool = String.forall isPathChar text

    let private isLetter (c: char) =
        (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')

    let private isDigit (c: char) = c >= '0' && c <= '9'

    let internal reads (capture: Capture) (c: char) : bool =
        match capture with
        | Capture.Text -> true
        | Capture.Integer -> isDigit c
        | Capture.Identifier -> isLetter c || isDigit c || c = '-' || c = '_'

    let private isName (name: string) =
        name.Length > 0
        && (isLetter name.[0] || name.[0] = '_')
        && String.forall (fun c -> isLetter c || isDigit c || c = '_') name

    /// Defects that keep a pattern from matching any path.
    let internal shapeDefects (pattern: Pattern) : PatternDefect list =
        match pattern with
        | [] -> [ PatternDefect.NoSegment ]
        | _ -> [
            for i, segment in List.indexed pattern do
                match segment with
                | Segment.Literal text when not (isPathText text) -> PatternDefect.NotPathText i
                | Segment.Capture(before, _, _, after) when not (isPathText before && isPathText after) ->
                    PatternDefect.NotPathText i
                | Segment.Trailing _ when i + 1 < pattern.Length -> PatternDefect.AfterTrailing(i + 1)
                | _ -> ()
          ]

    let private nameDefects (pattern: Pattern) : PatternDefect list =
        let folder (seen, defects) (i, segment) =
            match segment with
            | Segment.Literal _ -> seen, defects
            | Segment.Capture(_, name, _, _)
            | Segment.Trailing name ->
                if not (isName name) then
                    seen, PatternDefect.BadName i :: defects
                elif Set.contains name seen then
                    seen, PatternDefect.RepeatedName i :: defects
                else
                    Set.add name seen, defects

        pattern |> List.indexed |> List.fold folder (Set.empty, []) |> snd |> List.rev

    /// Everything that is wrong with a pattern. `read` never answers a pattern that has a defect.
    let defects (pattern: Pattern) : PatternDefect list =
        shapeDefects pattern @ nameDefects pattern

    let private captureName (capture: Capture) =
        match capture with
        | Capture.Text -> "text"
        | Capture.Integer -> "integer"
        | Capture.Identifier -> "identifier"

    let private escape (text: string) =
        text.Replace("{", "{{").Replace("}", "}}")

    let private writeSegment (segment: Segment) =
        match segment with
        | Segment.Literal text -> escape text
        | Segment.Capture(before, name, reads, after) ->
            escape before + "{" + name + ":" + captureName reads + "}" + escape after
        | Segment.Trailing name -> "{*" + name + "}"

    /// The text form of a pattern. For a pattern with no defect, `read` answers the same pattern.
    let write (pattern: Pattern) : string =
        pattern
        |> List.map (fun segment -> "/" + writeSegment segment)
        |> String.concat ""

    /// Literal text from `start`, unescaped, and where it stopped: at the end of the text, or at a `{` that opens
    /// a capture. `None` is a brace that is neither doubled nor an opening.
    let private readLiteral (text: string) (start: int) : (string * int) option =
        let literal = System.Text.StringBuilder()

        let rec go i =
            if i >= text.Length then
                Some(literal.ToString(), i)
            else
                let c = text.[i]

                if (c = '{' || c = '}') && i + 1 < text.Length && text.[i + 1] = c then
                    literal.Append c |> ignore
                    go (i + 2)
                elif c = '{' then
                    Some(literal.ToString(), i)
                elif c = '}' then
                    None
                else
                    literal.Append c |> ignore
                    go (i + 1)

        go start

    let private readCapture (at: int) (before: string) (body: string) (after: string) =
        if body.StartsWith '*' then
            if before = "" && after = "" then
                Ok(Segment.Trailing(body.Substring 1))
            else
                Error(NotAPattern.TextAroundTrailing at)
        else
            let colon = body.IndexOf ':'
            let name = if colon < 0 then "" else body.Substring(0, colon)

            match (if colon < 0 then "" else body.Substring(colon + 1)) with
            | "text" -> Ok(Segment.Capture(before, name, Capture.Text, after))
            | "integer" -> Ok(Segment.Capture(before, name, Capture.Integer, after))
            | "identifier" -> Ok(Segment.Capture(before, name, Capture.Identifier, after))
            | _ -> Error(NotAPattern.NotACapture at)

    let private readSegment (at: int) (text: string) : Result<Segment, NotAPattern> =
        match readLiteral text 0 with
        | None -> Error(NotAPattern.UnmatchedBrace at)
        | Some(literal, stop) when stop = text.Length -> Ok(Segment.Literal literal)
        | Some(before, opening) ->
            match text.IndexOf('}', opening) with
            | -1 -> Error(NotAPattern.UnmatchedBrace at)
            | closing ->
                match readLiteral text (closing + 1) with
                | None -> Error(NotAPattern.UnmatchedBrace at)
                | Some(_, stop) when stop < text.Length -> Error(NotAPattern.SecondCapture at)
                | Some(after, _) -> readCapture at before (text.Substring(opening + 1, closing - opening - 1)) after

    /// Read the text form of a pattern. What it accepts is exactly what `write` writes, so a pattern has one
    /// spelling; anything else is refused with the first reason found.
    let read (text: string) : Result<Pattern, NotAPattern> =
        if isNull text || not (text.StartsWith '/') then
            Error NotAPattern.NotRooted
        else
            let rec go at segments read =
                match segments with
                | [] -> Ok(List.rev read)
                | segment :: rest ->
                    match readSegment at segment with
                    | Ok value -> go (at + 1) rest (value :: read)
                    | Error why -> Error why

            match go 0 (List.ofArray (text.Substring(1).Split '/')) [] with
            | Error why -> Error why
            | Ok pattern ->
                match defects pattern with
                | [] -> Ok pattern
                | defect :: _ -> Error(NotAPattern.Defect defect)
