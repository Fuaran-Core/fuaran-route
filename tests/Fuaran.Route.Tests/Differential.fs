// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Test family `Proofs.Oracle`: the oracle extracted from `proofs/RouteModel.fst` and the shipped library answer
/// alike over the corpus and over drawn surfaces, requests and pattern texts. The library is passed in, so the same
/// comparison is also run against perturbed copies of it, which must fail.
module Fuaran.Route.Tests.Differential

open System
open System.Collections.Generic
open Expecto
open Fuaran.Route

(* ---- the library's values in the model's terms, and back ---- *)

let toText (text: string) : RouteModel.text =
    if isNull text then
        []
    else
        [ for c in text -> bigint (int c) ]

let ofText (text: RouteModel.text) : string =
    String [| for unit in text -> char (int unit) |]

let ofCaptured (captured: RouteModel.captured) : Captured = {
    Name = ofText captured.capture
    Value = ofText captured.value
}

let private toSegment (segment: Segment) : RouteModel.segment =
    match segment with
    | Segment.Literal text -> RouteModel.SLiteral(toText text)
    | Segment.Trailing name -> RouteModel.STrailing(toText name)
    | Segment.Capture(before, name, reads, after) ->
        let reads =
            match reads with
            | Capture.Text -> RouteModel.CText
            | Capture.Integer -> RouteModel.CInteger
            | Capture.Identifier -> RouteModel.CIdentifier

        RouteModel.SCapture(toText before, toText name, reads, toText after)

let private ofSegment (segment: RouteModel.segment) : Segment =
    match segment with
    | RouteModel.SLiteral text -> Segment.Literal(ofText text)
    | RouteModel.STrailing name -> Segment.Trailing(ofText name)
    | RouteModel.SCapture(before, name, reads, after) ->
        let reads =
            match reads with
            | RouteModel.CText -> Capture.Text
            | RouteModel.CInteger -> Capture.Integer
            | RouteModel.CIdentifier -> Capture.Identifier

        Segment.Capture(ofText before, ofText name, reads, ofText after)

let toMethod (method: Method) : RouteModel.http_method =
    match method with
    | Method.Get -> RouteModel.MGet
    | Method.Head -> RouteModel.MHead
    | Method.Post -> RouteModel.MPost
    | Method.Put -> RouteModel.MPut
    | Method.Patch -> RouteModel.MPatch
    | Method.Delete -> RouteModel.MDelete
    | Method.Options -> RouteModel.MOptions

let private toKind (kind: Kind) : RouteModel.kind =
    let matching (value: Match) : RouteModel.matching = {
        methods = value.Methods |> Set.toList |> List.map toMethod
        path = List.map toSegment value.Pattern
    }

    match kind with
    | Kind.Contract value -> RouteModel.KContract(matching value)
    | Kind.Session value -> RouteModel.KSession(matching value)
    | Kind.Page value -> RouteModel.KPage(matching value)
    | Kind.Asset value -> RouteModel.KAsset(matching value)
    | Kind.Fallback -> RouteModel.KFallback
    | Kind.Inbound value -> RouteModel.KInbound(matching value)
    | Kind.Raw value -> RouteModel.KRaw(matching value)

let toSurface (surface: Surface<'requirement>) : RouteModel.surface<'requirement> = {
    rows = [
        for row in surface.Rows ->
            {
                kind = toKind row.Kind
                requirement =
                    match row.Requirement with
                    | Requirement.Public reason -> RouteModel.RPublic(toText reason)
                    | Requirement.Required what -> RouteModel.RRequire what
                body_bytes = bigint row.Limits.BodyBytes
                flood =
                    match row.Limits.Flood with
                    | None -> RouteModel.ONone
                    | Some limit ->
                        RouteModel.OSome {
                            requests = bigint limit.Requests
                            window = bigint limit.WindowSeconds
                        }
                development_only = row.Exposure.DevelopmentOnly
            }
    ]
    reserved = surface.ReservedPrefixes |> List.map (List.map toSegment)
}

let private toRequest (request: Request) : RouteModel.request = {
    verb = toText request.Method
    target = toText request.Path
}

let private ofDefect (defect: RouteModel.defect) : PatternDefect =
    match defect with
    | RouteModel.DNoSegment -> PatternDefect.NoSegment
    | RouteModel.DUnit at -> PatternDefect.NotPathText(int at)
    | RouteModel.DAfterTrailing at -> PatternDefect.AfterTrailing(int at)
    | RouteModel.DName at -> PatternDefect.BadName(int at)
    | RouteModel.DRepeatedName at -> PatternDefect.RepeatedName(int at)

let private ofRefusal (refusal: RouteModel.refusal) : Refusal =
    match refusal with
    | RouteModel.FPattern(row, defect) -> Refusal.Pattern(int row, ofDefect defect)
    | RouteModel.FNoMethod row -> Refusal.NoMethod(int row)
    | RouteModel.FNoReason row -> Refusal.NoReason(int row)
    | RouteModel.FRaw row -> Refusal.RawRow(int row)
    | RouteModel.FOverlap(row, other, request) ->
        Refusal.Overlap(
            int row,
            int other,
            {
                Method = ofText request.verb
                Path = ofText request.target
            }
        )
    | RouteModel.FSecondFallback(row, other) -> Refusal.SecondFallback(int row, int other)
    | RouteModel.FPrefix(prefix, defect) ->
        let defect =
            match defect with
            | RouteModel.PEmpty -> PrefixDefect.NoSegment
            | RouteModel.PNotLiteral at -> PrefixDefect.NotLiteral(int at)
            | RouteModel.PEmptySegment at -> PrefixDefect.EmptySegment(int at)
            | RouteModel.PUnit at -> PrefixDefect.NotPathText(int at)

        Refusal.Prefix(int prefix, defect)
    | RouteModel.FRepeatedPrefix(prefix, other) -> Refusal.RepeatedPrefix(int prefix, int other)

let private ofReading (answer: RouteModel.read_answer) : Result<Pattern, NotAPattern> =
    match answer with
    | RouteModel.Read pattern -> Ok(List.map ofSegment pattern)
    | RouteModel.NotRead why ->
        Error(
            match why with
            | RouteModel.GNotRooted -> NotAPattern.NotRooted
            | RouteModel.GBrace at -> NotAPattern.UnmatchedBrace(int at)
            | RouteModel.GCapture at -> NotAPattern.NotACapture(int at)
            | RouteModel.GSecondCapture at -> NotAPattern.SecondCapture(int at)
            | RouteModel.GTextAroundTrailing at -> NotAPattern.TextAroundTrailing(int at)
            | RouteModel.GPattern defect -> NotAPattern.Defect(ofDefect defect)
        )

(* ---- the comparison ---- *)

/// What of the library is compared, over surfaces whose requirement is `'requirement`.
type private Library<'requirement> = {
    Refusals: RawRows -> Surface<'requirement> -> Refusal list
    Answer: ValidatedSurface<'requirement> -> Request -> Answer<'requirement> option
}

let private shipped<'requirement> : Library<'requirement> = {
    Refusals =
        fun raw surface ->
            match Surface.validate raw surface with
            | Ok _ -> []
            | Error refusals -> refusals
    Answer = Surface.answer
}

/// How often each case worth reaching was reached.
type Tally = Dictionary<string, int>

let reach (tally: Tally) (what: string) =
    tally.[what] <- 1 + (tally.TryGetValue what |> snd)

let private formOf (segment: Segment) =
    match segment with
    | Segment.Literal _ -> "a literal segment"
    | Segment.Capture("", _, _, "") -> "a bare capture"
    | Segment.Capture(_, _, _, "") -> "a capture with text before it"
    | Segment.Capture("", _, _, _) -> "a capture with text after it"
    | Segment.Capture _ -> "a capture with text on both sides"
    | Segment.Trailing _ -> "a trailing capture"

let private isAround (segment: Segment) =
    match segment with
    | Segment.Capture(before, _, _, after) -> before <> "" || after <> ""
    | _ -> false

let private matchingAt (surface: Surface<'requirement>) (row: int) =
    (Kind.matching surface.Rows.[row].Kind).Value

let private tallyRefusal (tally: Tally) (surface: Surface<'requirement>) (refusal: Refusal) =
    match refusal with
    | Refusal.Pattern(_, defect) ->
        match defect with
        | PatternDefect.NoSegment -> "refused: no segment"
        | PatternDefect.NotPathText _ -> "refused: not path text"
        | PatternDefect.AfterTrailing _ -> "refused: after a trailing capture"
        | PatternDefect.BadName _ -> "refused: a bad name"
        | PatternDefect.RepeatedName _ -> "refused: a repeated name"
        |> reach tally
    | Refusal.NoMethod _ -> reach tally "refused: no method"
    | Refusal.NoReason _ -> reach tally "refused: no reason"
    | Refusal.RawRow _ -> reach tally "refused: a raw row"
    | Refusal.SecondFallback _ -> reach tally "refused: a second fallback"
    | Refusal.Prefix _ -> reach tally "refused: a reserved prefix"
    | Refusal.RepeatedPrefix _ -> reach tally "refused: a repeated prefix"
    | Refusal.Overlap(row, other, _) ->
        reach tally "refused: an overlap"

        if
            List.exists isAround (matchingAt surface row).Pattern
            || List.exists isAround (matchingAt surface other).Pattern
        then
            reach tally "refused: an overlap through text around a capture"

        if Kind.caseRule surface.Rows.[row].Kind <> Kind.caseRule surface.Rows.[other].Kind then
            reach tally "refused: an overlap of a row that ignores case and one that does not"

let private tallyAnswer (tally: Tally) (surface: Surface<'requirement>) (request: Request) (answer: int option) =
    match answer with
    | None ->
        if request.Method = "GET" && request.Path.StartsWith '/' then
            reach tally "answered: a GET by no row"
    | Some at ->
        match Kind.matching surface.Rows.[at].Kind with
        | None -> reach tally "answered: by the fallback"
        | Some matching ->
            for segment in matching.Pattern do
                reach tally ("answered: through " + formOf segment)

            reach tally (sprintf "answered: under the case rule %A" (Kind.caseRule surface.Rows.[at].Kind))

/// Where the library and the oracle disagree over one surface and requests for it.
let private overSurface
    (library: Library<'requirement>)
    (tally: Tally)
    (surface: Surface<'requirement>)
    (requests: Request list)
    : string list =
    let model = toSurface surface

    [
        for raw in [ RawRows.Allowed; RawRows.Refused ] do
            let found = library.Refusals raw surface
            let expected = RouteModel.refusals raw.IsAllowed model |> List.map ofRefusal

            if found <> expected then
                sprintf "refusals, raw rows %A: library %A, oracle %A, over %A" raw found expected surface

            if raw.IsRefused then
                expected |> List.iter (tallyRefusal tally surface)

        match Surface.validate RawRows.Allowed surface with
        | Error _ -> ()
        | Ok valid ->
            reach tally "a valid surface"

            for request in requests do
                let found =
                    library.Answer valid request
                    |> Option.map (fun answer -> Observed.position valid answer.Row, answer.Captures)

                let expected =
                    match RouteModel.answer model (toRequest request) with
                    | RouteModel.ONone -> None
                    | RouteModel.OSome answer ->
                        Some(List.findIndex ((=) answer.answering) model.rows, List.map ofCaptured answer.read_from)

                tallyAnswer tally surface request (Option.map fst expected)

                if found <> expected then
                    sprintf "%A: library %A, oracle %A, over %A" request found expected surface
    ]

let private overDrawn (library: Library<int>) (tally: Tally) (seed: int) (count: int) : string list =
    let rng = Random seed

    [
        for _ in 1..count do
            let surface = Draw.surface rng
            yield! overSurface library tally surface (Draw.requests rng surface)
    ]

let private overText (text: string) : string list =
    let found = Pattern.read text
    let expected = RouteModel.read (toText text) |> ofReading

    [
        if found <> expected then
            sprintf "reading %A: library %A, oracle %A" text found expected
    ]

let private overPattern (pattern: Pattern) : string list =
    let model = List.map toSegment pattern

    [
        if Pattern.write pattern <> ofText (RouteModel.write model) then
            sprintf "writing %A" pattern
        if
            Pattern.defects pattern
            <> (RouteModel.pattern_defects model |> List.map ofDefect)
        then
            sprintf "the defects of %A" pattern
    ]

let none (disagreements: string list) =
    match disagreements with
    | [] -> ()
    | first :: _ -> failtestf "%d disagreement(s); the first: %s" disagreements.Length first

let seeds = [ 20261229; 4099; 73 ]

let private surfacesPerSeed = 6000

/// Every case the drawn surfaces and requests must reach, each at least this many times.
let private mustReach = [
    "a valid surface", 1000
    "answered: through a literal segment", 200
    "answered: through a bare capture", 200
    "answered: through a capture with text before it", 100
    "answered: through a capture with text after it", 100
    "answered: through a capture with text on both sides", 100
    "answered: through a trailing capture", 100
    "answered: by the fallback", 100
    "answered: a GET by no row", 100
    "answered: under the case rule Exact", 200
    "answered: under the case rule IgnoreAsciiCase", 200
    "refused: no segment", 20
    "refused: not path text", 20
    "refused: after a trailing capture", 20
    "refused: a bad name", 20
    "refused: a repeated name", 20
    "refused: no method", 20
    "refused: no reason", 20
    "refused: a raw row", 100
    "refused: an overlap", 100
    "refused: an overlap through text around a capture", 100
    "refused: an overlap of a row that ignores case and one that does not", 50
    "refused: a second fallback", 50
    "refused: a reserved prefix", 50
    "refused: a repeated prefix", 50
]

/// The library with a request's path folded before it is matched: an exact row then answers what it should not.
let private foldingEveryPath = {
    shipped<int> with
        Answer =
            fun valid request ->
                Surface.answer valid {
                    request with
                        Path = request.Path.ToLowerInvariant()
                }
}

/// The library with validation stopping at the first refusal.
let private stoppingAtTheFirst = {
    shipped<int> with
        Refusals = fun raw surface -> shipped.Refusals raw surface |> List.truncate 1
}

let tests =
    testList "Proofs.Oracle" [
        testCase "the oracle and the library agree on every vector of the corpus" (fun () ->
            let tally = Tally()

            none [
                for vector in Corpus.patterns.Value do
                    yield! overText vector.Text

                    match vector.Expected with
                    | Ok pattern -> yield! overPattern pattern
                    | Error _ -> ()

                for vector in Corpus.requests.Value do
                    yield! overSurface shipped tally vector.Surface (List.map fst vector.Requests)

                for vector in Corpus.refusals.Value do
                    yield! overSurface shipped tally vector.Surface []
            ])

        for seed in seeds do
            testCase
                (sprintf "the oracle and the library agree over drawn surfaces and requests, seed %d" seed)
                (fun () -> none (overDrawn shipped (Tally()) seed surfacesPerSeed))

        testCase "the oracle and the library agree over drawn pattern texts" (fun () ->
            let rng = Random 20261230

            none [
                for _ in 1..20000 do
                    yield! overText (Draw.patternText rng)
                    yield! overPattern (Draw.pattern rng)
            ])

        testCase "the oracle and the library give every kind the same class and case rule" (fun () ->
            let matching = { Methods = Set.empty; Pattern = [] }

            let kinds = [
                Kind.Contract matching
                Kind.Session matching
                Kind.Page matching
                Kind.Asset matching
                Kind.Fallback
                Kind.Inbound matching
                Kind.Raw matching
            ]

            for kind in kinds do
                let expected =
                    match RouteModel.class_of (toKind kind) with
                    | RouteModel.LApi -> RouteClass.Api
                    | RouteModel.LPage -> RouteClass.Page
                    | RouteModel.LAsset -> RouteClass.Asset
                    | RouteModel.LInbound -> RouteClass.Inbound

                Expect.equal (Kind.classOf kind) expected (sprintf "the class of %A" kind)

                let expected =
                    match RouteModel.case_rule_of (toKind kind) with
                    | RouteModel.Exact -> CaseRule.Exact
                    | RouteModel.IgnoreAsciiCase -> CaseRule.IgnoreAsciiCase

                Expect.equal (Kind.caseRule kind) expected (sprintf "the case rule of %A" kind))

        testCase "the drawn surfaces and requests reach every case worth reaching" (fun () ->
            let tally = Tally()

            for seed in seeds do
                overDrawn shipped tally seed surfacesPerSeed |> ignore

            for what, least in mustReach do
                let reached = tally.TryGetValue what |> snd
                Expect.isGreaterThanOrEqual reached least what)

        testCase "a library that folds every path fails the comparison" (fun () ->
            Expect.isNonEmpty (overDrawn foldingEveryPath (Tally()) seeds.Head 1000) "it disagrees with the oracle")

        testCase "a library that stops at the first refusal fails the comparison" (fun () ->
            Expect.isNonEmpty (overDrawn stoppingAtTheFirst (Tally()) seeds.Head 1000) "it disagrees with the oracle")
    ]
