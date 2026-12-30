// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.Route

/// A request, as far as a match reads it: the method and the path. The path is taken as given. It is not decoded
/// or normalised here, and it carries no query.
type Request = { Method: string; Path: string }

module internal Path =

    /// The segments of a path, or `None` for a text that is not one: it begins with `/`, holds no `?` and no `#`,
    /// and is divided at every later `/`.
    let segments (path: string) : string list option =
        match path with
        | null -> None
        | _ when path.StartsWith '/' && not (path.Contains '?' || path.Contains '#') ->
            Some(List.ofArray (path.Substring(1).Split '/'))
        | _ -> None

    let ofSegments (segments: string list) : string =
        segments |> List.map (fun segment -> "/" + segment) |> String.concat ""

module internal Matching =

    let private fold (c: char) =
        if c >= 'A' && c <= 'Z' then char (int c + 32) else c

    let private same (rule: CaseRule) (a: char) (b: char) =
        match rule with
        | CaseRule.Exact -> a = b
        | CaseRule.IgnoreAsciiCase -> fold a = fold b

    /// Whether `literal` stands in `text` from `start`. The caller has checked that it fits.
    let private stands (rule: CaseRule) (literal: string) (text: string) (start: int) =
        let mutable i = 0

        while i < literal.Length && same rule literal.[i] text.[start + i] do
            i <- i + 1

        i = literal.Length

    let sameText (rule: CaseRule) (a: string) (b: string) : bool =
        a.Length = b.Length && stands rule a b 0

    let segmentMatches (rule: CaseRule) (segment: Segment) (text: string) : bool =
        match segment with
        | Segment.Literal literal -> sameText rule literal text
        | Segment.Capture(before, _, reads, after) ->
            let stop = text.Length - after.Length

            stop > before.Length
            && stands rule before text 0
            && stands rule after text stop
            && String.forall (Pattern.reads reads) (text.Substring(before.Length, stop - before.Length))
        | Segment.Trailing _ -> false

    /// What a trailing capture takes: one segment or more, and not one empty segment alone.
    let private takesRest (segments: string list) =
        match segments with
        | []
        | [ "" ] -> false
        | _ -> true

    let rec patternMatches (rule: CaseRule) (pattern: Pattern) (segments: string list) : bool =
        match pattern, segments with
        | [], [] -> true
        | [ Segment.Trailing _ ], _ -> takesRest segments
        | segment :: pattern, text :: segments ->
            segmentMatches rule segment text && patternMatches rule pattern segments
        | _ -> false

    let private around (segment: Segment) =
        match segment with
        | Segment.Literal text -> text, ""
        | Segment.Capture(before, _, _, after) -> before, after
        | Segment.Trailing _ -> "", ""

    /// The one text of this length worth trying for two segments: the literal text of each in its place, the
    /// first segment's written last, and `0`, which every capture reads, wherever neither says anything.
    let private candidate (first: Segment) (second: Segment) (length: int) : string option =
        let before1, after1 = around first
        let before2, after2 = around second

        if List.exists (fun (text: string) -> text.Length > length) [ before1; after1; before2; after2 ] then
            None
        else
            let text = Array.create length '0'

            let put (literal: string) start =
                literal |> String.iteri (fun i c -> text.[start + i] <- c)

            put after2 (length - after2.Length)
            put before2 0
            put after1 (length - after1.Length)
            put before1 0
            Some(System.String text)

    /// A text both segments match, if there is one. If any text does, then the candidate of its length does, and a
    /// text longer than the longer texts before and after with one character between them can be shortened; so the
    /// search is complete.
    let private segmentOverlap rule1 segment1 rule2 segment2 : string option =
        let before1, after1 = around segment1
        let before2, after2 = around segment2

        let both text =
            segmentMatches rule1 segment1 text && segmentMatches rule2 segment2 text

        // The segment that compares exactly has the last word on a character both of them name.
        let candidateOf =
            match rule1 with
            | CaseRule.Exact -> candidate segment1 segment2
            | CaseRule.IgnoreAsciiCase -> candidate segment2 segment1

        seq { max before1.Length before2.Length + 1 + max after1.Length after2.Length .. -1 .. 0 }
        |> Seq.tryPick (candidateOf >> Option.filter both)

    /// One path the pattern matches.
    let private example (pattern: Pattern) : string list =
        pattern
        |> List.map (fun segment ->
            match segment with
            | Segment.Literal text -> text
            | Segment.Capture(before, _, _, after) -> before + "0" + after
            | Segment.Trailing _ -> "0")

    /// Segments both patterns match, if there are any. Neither pattern has a shape defect.
    let rec patternOverlap rule1 (pattern1: Pattern) rule2 (pattern2: Pattern) : string list option =
        match pattern1, pattern2 with
        | [], [] -> Some []
        | [ Segment.Trailing _ ], other
        | other, [ Segment.Trailing _ ] -> Some(example other) |> Option.filter takesRest
        | segment1 :: rest1, segment2 :: rest2 ->
            segmentOverlap rule1 segment1 rule2 segment2
            |> Option.bind (fun text -> patternOverlap rule1 rest1 rule2 rest2 |> Option.map (fun rest -> text :: rest))
        | _ -> None
