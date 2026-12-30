// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.Route

/// Every route an application serves, before validation.
type Surface<'requirement> = {
    /// The rows. Their order means nothing.
    Rows: Row<'requirement> list
    /// Path prefixes the fallback does not answer under. Rows may sit under them. Each is a pattern of literal
    /// segments, compared by whole segments and without regard to ASCII case.
    ReservedPrefixes: Pattern list
}

/// Whether a surface may hold raw rows.
[<RequireQualifiedAccess>]
type RawRows =
    | Allowed
    | Refused

/// What is wrong with a reserved prefix. Each but the first names the position of a segment, from 0.
[<RequireQualifiedAccess>]
type PrefixDefect =
    /// The prefix has no segment.
    | NoSegment
    /// The segment is a capture.
    | NotLiteral of segment: int
    /// The segment is empty.
    | EmptySegment of segment: int
    /// The segment's text holds `/`, `?` or `#`.
    | NotPathText of segment: int

/// Why a surface is not valid. Each refusal names its rows, or its reserved prefixes, by position from 0.
[<RequireQualifiedAccess>]
type Refusal =
    /// The row's pattern is not one.
    | Pattern of row: int * defect: PatternDefect
    /// The row lists no method.
    | NoMethod of row: int
    /// The row is public and its reason is blank.
    | NoReason of row: int
    /// The row is raw, and the surface was validated with raw rows refused.
    | RawRow of row: int
    /// Two rows can match one request; the request is one that both match.
    | Overlap of row: int * other: int * request: Request
    /// The surface has a fallback already.
    | SecondFallback of row: int * other: int
    /// The reserved prefix is not one.
    | Prefix of prefix: int * defect: PrefixDefect
    /// The reserved prefix is declared twice.
    | RepeatedPrefix of prefix: int * other: int

/// A surface validation found nothing wrong with. Only `Surface.validate` makes one.
[<Sealed>]
type ValidatedSurface<'requirement> internal (surface: Surface<'requirement>) =
    let rawRows = surface.Rows |> List.filter _.Kind.IsRaw |> List.length

    /// The surface that was validated.
    member _.Surface = surface

    /// How many of its rows are raw.
    member _.RawRowCount = rawRows

/// The row that answers a request, with what the captures of its pattern read, in the pattern's order. The fallback
/// has no captures.
type Answer<'requirement> = {
    Row: Row<'requirement>
    Captures: Captured list
}

/// Validate a surface, and find the row that answers a request.
[<RequireQualifiedAccess>]
module Surface =

    let private refusalsOfRow (raw: RawRows) (i: int) (row: Row<'requirement>) = [
        match Kind.matching row.Kind with
        | None -> ()
        | Some matching ->
            for defect in Pattern.defects matching.Pattern do
                Refusal.Pattern(i, defect)

            if Set.isEmpty matching.Methods then
                Refusal.NoMethod i

        match row.Requirement with
        | Requirement.Public reason when String.forall (fun c -> c <= ' ') reason -> Refusal.NoReason i
        | _ -> ()

        if row.Kind.IsRaw && raw.IsRefused then
            Refusal.RawRow i
    ]

    /// A request both rows match, if there is one. A pattern with a shape defect matches nothing, and is refused
    /// for the defect.
    let private overlap (row1: Row<'requirement>) (row2: Row<'requirement>) : Request option =
        match Kind.matching row1.Kind, Kind.matching row2.Kind with
        | Some match1, Some match2 when
            Pattern.shapeDefects match1.Pattern = []
            && Pattern.shapeDefects match2.Pattern = []
            ->
            Set.intersect match1.Methods match2.Methods
            |> Seq.tryHead
            |> Option.bind (fun method ->
                Matching.patternOverlap
                    (Kind.caseRule row1.Kind)
                    match1.Pattern
                    (Kind.caseRule row2.Kind)
                    match2.Pattern
                |> Option.map (fun segments -> {
                    Method = Method.write method
                    Path = Path.ofSegments segments
                }))
        | _ -> None

    let private pairs (items: 'item list) = [
        let indexed = List.indexed items

        for i, item in indexed do
            for later in List.skip (i + 1) indexed do
                (i, item), later
    ]

    let private prefixDefects (prefix: Pattern) = [
        if prefix.IsEmpty then
            PrefixDefect.NoSegment

        for i, segment in List.indexed prefix do
            match segment with
            | Segment.Literal "" -> PrefixDefect.EmptySegment i
            | Segment.Literal text when Pattern.isPathText text -> ()
            | Segment.Literal _ -> PrefixDefect.NotPathText i
            | Segment.Capture _
            | Segment.Trailing _ -> PrefixDefect.NotLiteral i
    ]

    let private isLiteral (text: string) (segment: Segment) =
        match segment with
        | Segment.Literal literal -> Matching.sameText CaseRule.IgnoreAsciiCase literal text
        | _ -> false

    /// Whether a path is under a reserved prefix.
    let internal isUnder (segments: string list) (prefix: Pattern) : bool =
        prefix.Length <= segments.Length
        && List.forall2 isLiteral (List.take prefix.Length segments) prefix

    let private samePrefix (prefix: Pattern) (other: Pattern) =
        prefix.Length = other.Length
        && List.forall2
            (fun segment other ->
                match segment with
                | Segment.Literal text -> isLiteral text other
                | _ -> false)
            prefix
            other

    /// Every refusal of a surface: those of each row, then the overlaps, then the fallbacks after the first, then
    /// those of the reserved prefixes, each by position. There is no early exit.
    let private refusals (raw: RawRows) (surface: Surface<'requirement>) : Refusal list = [
        for i, row in List.indexed surface.Rows do
            yield! refusalsOfRow raw i row

        for (i, row), (j, other) in pairs surface.Rows do
            match overlap row other with
            | Some request -> Refusal.Overlap(i, j, request)
            | None -> ()

        match
            surface.Rows
            |> List.indexed
            |> List.filter (fun (_, row) -> row.Kind.IsFallback)
        with
        | (first, _) :: later ->
            for i, _ in later do
                Refusal.SecondFallback(first, i)
        | [] -> ()

        for i, prefix in List.indexed surface.ReservedPrefixes do
            for defect in prefixDefects prefix do
                Refusal.Prefix(i, defect)

        for (i, prefix), (j, other) in pairs surface.ReservedPrefixes do
            if samePrefix prefix other then
                Refusal.RepeatedPrefix(i, j)
    ]

    /// Validate a surface: a validated surface, or every refusal it earns. In a validated surface at most one row
    /// matches any request.
    let validate
        (raw: RawRows)
        (surface: Surface<'requirement>)
        : Result<ValidatedSurface<'requirement>, Refusal list> =
        match refusals raw surface with
        | [] -> Ok(ValidatedSurface surface)
        | found -> Error found

    let private readBy (method: Method) (segments: string list) (row: Row<'requirement>) =
        match Kind.matching row.Kind with
        | Some matching when Set.contains method matching.Methods ->
            Matching.read (Kind.caseRule row.Kind) matching.Pattern segments
            |> Option.map (fun captures -> { Row = row; Captures = captures })
        | _ -> None

    /// The answer over the rows that `exists` holds of. A valid surface with rows left out is a valid surface.
    let internal answerAmong
        (exists: Row<'requirement> -> bool)
        (validated: ValidatedSurface<'requirement>)
        (request: Request)
        : Answer<'requirement> option =
        let surface = validated.Surface

        match Method.read request.Method, Path.segments request.Path with
        | Some method, Some segments ->
            match List.tryPick (fun row -> if exists row then readBy method segments row else None) surface.Rows with
            | Some answer -> Some answer
            | None when method.IsGet && not (List.exists (isUnder segments) surface.ReservedPrefixes) ->
                surface.Rows
                |> List.tryFind (fun row -> row.Kind.IsFallback && exists row)
                |> Option.map (fun row -> { Row = row; Captures = [] })
            | None -> None
        | _ -> None

    /// The row that answers a request with what its captures read, or none: the row that matches it; or the fallback,
    /// when no row matches, the method is GET and the path is outside every reserved prefix. The order of the rows
    /// does not change the answer.
    let answer (validated: ValidatedSurface<'requirement>) (request: Request) : Answer<'requirement> option =
        answerAmong (fun _ -> true) validated request

    /// The row that answers a request, as `answer` finds it, or none.
    let find (validated: ValidatedSurface<'requirement>) (request: Request) : Row<'requirement> option =
        answer validated request |> Option.map _.Row
