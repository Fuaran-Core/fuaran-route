// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Test family `Proofs.Decision`: the oracle extracted from `proofs/DecisionModel.fst` and the shipped library decide
/// alike, and ask the same stages the same things in the same order, over the corpus and over drawn surfaces, rules,
/// requests and stage answers. The library is passed in, so the same comparison is also run against perturbed copies
/// of it, which must fail.
module Fuaran.Route.Tests.DecisionDifferential

open System
open Expecto
open Fuaran.Route
open Fuaran.Route.Tests.Differential

(* ---- the library's values in the model's terms, and back ---- *)

let private toRules (rules: HeadRules) : DecisionModel.head_rules =
    let toLimit (limit: HeaderLimit) : DecisionModel.header_limit = {
        most_fields = bigint limit.Fields
        most_units = bigint limit.Characters
    }

    {
        hosts = List.map toText rules.Hosts
        api = toLimit rules.Headers.Api
        page = toLimit rules.Headers.Page
        asset = toLimit rules.Headers.Asset
        inbound = toLimit rules.Headers.Inbound
        development = rules.DevelopmentBuild
    }

let private toHead (request: RequestHead) : DecisionModel.head_request = {
    verb_text = toText request.Method
    raw_target = toText request.Target
    headers = [
        for header in request.Headers ->
            {
                field = toText header.Field
                content = toText header.Content
            }
    ]
    unannounced = request.UnannouncedBody
}

let private ofMethod (method: RouteModel.http_method) : Method =
    match method with
    | RouteModel.MGet -> Method.Get
    | RouteModel.MHead -> Method.Head
    | RouteModel.MPost -> Method.Post
    | RouteModel.MPut -> Method.Put
    | RouteModel.MPatch -> Method.Patch
    | RouteModel.MDelete -> Method.Delete
    | RouteModel.MOptions -> Method.Options

let private ofRefused (refused: DecisionModel.refused) : Refused = {
    Reason =
        match refused.reason with
        | DecisionModel.WNotOriginForm -> Reason.NotOriginForm
        | DecisionModel.WEncodedSlash -> Reason.EncodedSlash
        | DecisionModel.WDotSegment -> Reason.DotSegment
        | DecisionModel.WBackslash -> Reason.Backslash
        | DecisionModel.WNul -> Reason.Nul
        | DecisionModel.WOverlong -> Reason.OverlongEncoding
        | DecisionModel.WMalformed -> Reason.MalformedEncoding
        | DecisionModel.WHost -> Reason.HostNotDeclared
        | DecisionModel.WNoRow -> Reason.NoRow
        | DecisionModel.WMethod -> Reason.MethodNotAnswered
        | DecisionModel.WBody -> Reason.BodyNotTaken
        | DecisionModel.WManyHeaders -> Reason.TooManyHeaders
        | DecisionModel.WLargeHeader -> Reason.HeaderTooLarge
        | DecisionModel.WCredential -> Reason.CredentialRefused
        | DecisionModel.WNotIdentified -> Reason.NotIdentified
        | DecisionModel.WCrossSite -> Reason.CrossSite
        | DecisionModel.WNotAdmitted -> Reason.NotAdmitted
        | DecisionModel.WFlood -> Reason.FloodLimitReached
    Told =
        match refused.told with
        | DecisionModel.TBadRequest -> Told.BadRequest
        | DecisionModel.TNotFound -> Told.NotFound
        | DecisionModel.TMethodNotAllowed allowed -> Told.MethodNotAllowed(allowed |> List.map ofMethod |> Set.ofList)
        | DecisionModel.TBodyTooLarge -> Told.BodyTooLarge
        | DecisionModel.THeadersTooLarge -> Told.HeadersTooLarge
        | DecisionModel.TSignIn -> Told.SignIn
        | DecisionModel.TForbidden -> Told.Forbidden
        | DecisionModel.TTooManyRequests -> Told.TooManyRequests
}

let private toCaller (caller: Caller<'principal, 'scope>) : DecisionModel.caller<'principal, 'scope> =
    match caller with
    | Caller.Anonymous -> DecisionModel.Nobody
    | Caller.Identified(principal, scope) -> DecisionModel.Known(principal, scope)

let private ofCaller (caller: DecisionModel.caller<'principal, 'scope>) : Caller<'principal, 'scope> =
    match caller with
    | DecisionModel.Nobody -> Caller.Anonymous
    | DecisionModel.Known(principal, scope) -> Caller.Identified(principal, scope)

(* ---- the comparison ---- *)

/// One question for the decision: everything it reads.
type Question<'principal, 'scope, 'requirement> = {
    Surface: ValidatedSurface<'requirement>
    Rules: HeadRules
    Stages: Stages<'principal, 'scope, 'requirement>
    Request: RequestHead
}

/// What the oracle answers: the verdict, and the calls in order.
let expected (question: Question<'principal, 'scope, 'requirement>) =
    let model = toSurface question.Surface.Surface
    let rules = toRules question.Rules
    let request = toHead question.Request
    let position row = List.findIndex ((=) row) model.rows

    let rowOf row =
        question.Surface.Surface.Rows.[position row]

    let stages = question.Stages

    let toLimit (row: RouteModel.row<'requirement>) = (rowOf row).Limits.Flood.Value

    // The library's stages, asked with the model's own values: a stage the oracle calls answers as the library's does.
    let answers: DecisionModel.stages<'requirement, 'principal, 'scope> = {
        identify =
            fun _ ->
                match stages.Identify question.Request |> Async.RunSynchronously with
                | Identity.Identified principal -> DecisionModel.IIdentified principal
                | Identity.Anonymous -> DecisionModel.IAnonymous
                | Identity.Refused -> DecisionModel.IRefused
        is_cross_site = fun _ -> stages.IsCrossSite question.Request |> Async.RunSynchronously
        narrow = fun principal row -> stages.Narrow principal (rowOf row) |> Async.RunSynchronously
        admit =
            fun principal scope requirement ->
                match stages.Admit principal scope requirement |> Async.RunSynchronously with
                | Admittance.Admitted -> DecisionModel.AAdmitted
                | Admittance.NeedsApproval -> DecisionModel.ANeedsApproval
                | Admittance.Refused -> DecisionModel.ARefused
        within_flood =
            fun _ caller row _ ->
                stages.IsWithinFloodLimit question.Request (ofCaller caller) (rowOf row) (toLimit row)
                |> Async.RunSynchronously
    }

    let matched (value: DecisionModel.matched<'requirement>) : Observed.Matched = {
        Row = position value.found
        Captures = List.map ofCaptured value.read_by
    }

    let outcome = DecisionModel.decide rules model answers request

    let verdict =
        match outcome.verdict with
        | DecisionModel.VServe admission -> Observed.Answered.Serve(ofCaller admission.from, matched admission.about)
        | DecisionModel.VNeedsApproval approval ->
            Observed.Answered.NeedsApproval(
                approval.asker,
                approval.under_scope,
                approval.what,
                matched approval.for_match
            )
        | DecisionModel.VRefused refused -> Observed.Answered.Refused(ofRefused refused)

    // Every stage is asked about the row the head step matched, so the model's calls do not repeat it.
    let row =
        match DecisionModel.head rules model request with
        | DecisionModel.HMatched value -> position value.found
        | DecisionModel.HRefused _ -> -1

    let calls =
        outcome.calls
        |> List.map (fun call ->
            match call with
            | DecisionModel.CIdentify -> Observed.Call.Identify
            | DecisionModel.CCrossSite -> Observed.Call.IsCrossSite
            | DecisionModel.CNarrow principal -> Observed.Call.Narrow(principal, row)
            | DecisionModel.CAdmit(principal, scope, requirement) -> Observed.Call.Admit(principal, scope, requirement)
            | DecisionModel.CFlood(caller, limit) ->
                Observed.Call.IsWithinFloodLimit(
                    ofCaller caller,
                    row,
                    {
                        Requests = uint32 limit.requests
                        WindowSeconds = uint32 limit.window
                    }
                ))

    verdict, calls

/// The row the head step has when it matches a request or refuses it for the row's own rules, by its position. A host
/// that keeps a record of a refusal names it.
let rowReached (question: Question<'principal, 'scope, 'requirement>) : int option =
    let model = toSurface question.Surface.Surface
    let rules = toRules question.Rules
    let request = toHead question.Request

    let reached =
        match DecisionModel.head rules model request with
        | DecisionModel.HMatched _ -> true
        | DecisionModel.HRefused refused ->
            match refused.reason with
            | DecisionModel.WBody
            | DecisionModel.WManyHeaders
            | DecisionModel.WLargeHeader -> true
            | _ -> false

    if reached then
        match
            DecisionModel.head_answer
                (DecisionModel.existing rules model)
                request.verb_text
                (DecisionModel.path_part request.raw_target)
        with
        | RouteModel.OSome found -> Some(List.findIndex ((=) found.answering) model.rows)
        | RouteModel.ONone -> None
    else
        None

/// What of the library is compared.
type private Library<'principal, 'scope, 'requirement> =
    HeadRules
        -> ValidatedSurface<'requirement>
        -> Stages<'principal, 'scope, 'requirement>
        -> RequestHead
        -> Async<Verdict<'principal, 'scope, 'requirement>>

/// The stages, noting each time one is given another request than the one that was asked about.
let private about (request: RequestHead) (others: ResizeArray<string>) (stages: Stages<_, _, _>) =
    let note (given: RequestHead) =
        if given <> request then
            others.Add(sprintf "a stage was given %A for %A" given request)

    {
        stages with
            Identify =
                fun given ->
                    note given
                    stages.Identify given
            IsCrossSite =
                fun given ->
                    note given
                    stages.IsCrossSite given
            IsWithinFloodLimit =
                fun given caller row limit ->
                    note given
                    stages.IsWithinFloodLimit given caller row limit
    }

let caseOf (value: 'union) =
    let case, _ =
        Microsoft.FSharp.Reflection.FSharpValue.GetUnionFields(value, typeof<'union>)

    case.Name

let private tallyVerdict (tally: Tally) (question: Question<_, _, _>) verdict calls =
    match verdict with
    | Observed.Answered.Serve(caller, matched) ->
        reach tally ("served: " + caseOf caller)

        if not matched.Captures.IsEmpty then
            reach tally "served: with captures"

        if Async.RunSynchronously(question.Stages.Identify question.Request) = Identity.Refused then
            reach tally "served: with what was presented not good"
    | Observed.Answered.NeedsApproval _ -> reach tally "needs approval"
    | Observed.Answered.Refused refused ->
        reach tally ("refused: " + caseOf refused.Reason)
        reach tally ("told: " + caseOf refused.Told)

        if
            refused.Told = Told.NotFound
            && refused.Reason <> Reason.NoRow
            && refused.Reason <> Reason.MethodNotAnswered
        then
            reach tally "told nothing by a row of a development build"

    reach tally (sprintf "asked: %d stage(s)" (List.length calls))

    if List.contains Observed.Call.IsCrossSite calls then
        reach tally "asked: the cross-site check"

    if
        not question.Rules.DevelopmentBuild
        && question.Surface.Surface.Rows |> List.exists _.Exposure.DevelopmentOnly
    then
        reach tally "a surface with a row this build does not have"

/// Where the library and the oracle disagree over one question.
let private over (library: Library<_, _, _>) (tally: Tally) (question: Question<_, _, _>) : string list =
    let answer = expected question
    let others = ResizeArray()

    let found =
        Observed.observe question.Surface (about question.Request others question.Stages) (fun stages ->
            library question.Rules question.Surface stages question.Request)

    answer ||> tallyVerdict tally question

    [
        yield! others

        if found <> answer then
            sprintf
                "%A: library %A, oracle %A, over %A under %A"
                question.Request
                found
                answer
                question.Surface.Surface
                question.Rules
    ]

let drawnSurfaces (rng: Random) (count: int) = [
    for _ in 1..count do
        let surface = Draw.decidedSurface rng

        match Surface.validate RawRows.Allowed surface with
        | Ok valid -> valid
        | Error _ -> ()
]

let private overDrawn (library: Library<string, int, int>) (tally: Tally) (seed: int) (count: int) =
    let rng = Random seed

    [
        for surface in drawnSurfaces rng count do
            let rules = Draw.headRules rng

            for request in Draw.requestHeads rng surface.Surface do
                yield!
                    over library tally {
                        Surface = surface
                        Rules = rules
                        Stages = Draw.stages rng
                        Request = request
                    }
    ]

let private surfacesPerSeed = 3000

/// The cases a decision never answers: they come of serving a request that was admitted.
let private onlyInServing =
    set [
        caseOf Reason.BodyPastLimit
        caseOf Reason.NotVerified
        caseOf Reason.TimeLimitReached
        caseOf Reason.ServingFailed
        caseOf Told.TimedOut
        caseOf Told.Failed
    ]

let private casesOfType (union: Type) = [
    for case in Microsoft.FSharp.Reflection.FSharpType.GetUnionCases union do
        if not (onlyInServing.Contains case.Name) then
            case.Name
]

let private mustReach = [
    for reason in casesOfType typeof<Reason> do
        "refused: " + reason, 20
    for told in casesOfType typeof<Told> do
        "told: " + told, 20
    "told nothing by a row of a development build", 20
    "a surface with a row this build does not have", 100
    "served: Anonymous", 20
    "served: Identified", 20
    "served: with captures", 20
    "served: with what was presented not good", 20
    "needs approval", 20
    "asked: the cross-site check", 20
    for stages in 0..5 do
        sprintf "asked: %d stage(s)" stages, 20
]

(* ---- perturbed libraries, each a mistake the comparison must see ---- *)

/// The flood limit is counted before the caller is admitted, and not after.
let private countingBeforeAdmitting: Library<string, int, int> =
    fun rules surface stages request ->
        match Decision.head rules surface request with
        | Error refused -> async.Return(Verdict.Refused refused)
        | Ok matched ->
            let mutable counted = None

            let count caller = async {
                match matched.Row.Limits.Flood with
                | None -> ()
                | Some limit ->
                    let! within = stages.IsWithinFloodLimit request caller matched.Row limit
                    counted <- Some within
            }

            Decision.admit
                {
                    stages with
                        Admit =
                            fun principal scope requirement -> async {
                                do! count (Caller.Identified(principal, scope))
                                return! stages.Admit principal scope requirement
                            }
                        IsWithinFloodLimit =
                            fun request caller row limit ->
                                match counted with
                                | Some within -> async.Return within
                                | None -> stages.IsWithinFloodLimit request caller row limit
                }
                matched

/// The target is decoded before it is read.
let private decodingFirst: Library<string, int, int> =
    fun rules surface stages request ->
        Decision.decide rules surface stages {
            request with
                Target = Uri.UnescapeDataString request.Target
        }

/// Every row is there in every build.
let private showingEveryRow: Library<string, int, int> =
    fun rules surface stages request -> Decision.decide { rules with DevelopmentBuild = true } surface stages request

/// The scope the narrow stage answered is asked for and not used.
let private ignoringTheScope: Library<string, int, int> =
    fun rules surface stages request ->
        Decision.decide
            rules
            surface
            {
                stages with
                    Narrow =
                        fun principal row -> async {
                            let! _ = stages.Narrow principal row
                            return 0
                        }
            }
            request

/// What is not good is refused on every row, a public one too.
let private refusingOnEveryRow: Library<string, int, int> =
    fun rules surface stages request ->
        match Decision.head rules surface request with
        | Error refused -> async.Return(Verdict.Refused refused)
        | Ok matched -> async {
            match! stages.Identify request with
            | Identity.Refused ->
                return
                    Verdict.Refused {
                        Reason = Reason.CredentialRefused
                        Told =
                            if matched.Row.Exposure.DevelopmentOnly then
                                Told.NotFound
                            else
                                Told.SignIn
                    }
            | identity ->
                return!
                    Decision.admit
                        {
                            stages with
                                Identify = fun _ -> async.Return identity
                        }
                        matched
          }

let tests =
    testList "Proofs.Decision" [
        testCase "the oracle and the library agree on every vector of the corpus" (fun () ->
            none [
                for vector in Corpus.heads.Value do
                    for request, _ in vector.Requests do
                        // A null is read as empty before anything else, and the model has no null.
                        let request = {
                            request with
                                Method = Option.ofObj request.Method |> Option.defaultValue ""
                                Target = Option.ofObj request.Target |> Option.defaultValue ""
                                Headers = [
                                    for header in request.Headers ->
                                        {
                                            Field = Option.ofObj header.Field |> Option.defaultValue ""
                                            Content = Option.ofObj header.Content |> Option.defaultValue ""
                                        }
                                ]
                        }

                        yield!
                            over Decision.decide (Tally()) {
                                Surface = CorpusTests.validated vector.Surface
                                Rules = vector.Rules
                                Request = request
                                Stages = {
                                    Identify = fun _ -> async.Return(Identity.Identified "ann")
                                    IsCrossSite = fun _ -> async.Return false
                                    Narrow = fun _ _ -> async.Return 1
                                    Admit = fun _ _ _ -> async.Return Admittance.Admitted
                                    IsWithinFloodLimit = fun _ _ _ _ -> async.Return true
                                }
                            }

                for vector in Corpus.decisions.Value do
                    yield!
                        over Decision.decide (Tally()) {
                            Surface = CorpusTests.validated vector.Surface
                            Rules = vector.Rules
                            Request = vector.Request
                            Stages = vector.Stages
                        }
            ])

        for seed in seeds do
            testCase (sprintf "the oracle and the library agree over drawn decisions, seed %d" seed) (fun () ->
                none (overDrawn Decision.decide (Tally()) seed surfacesPerSeed))

        testCase "the drawn decisions reach every case worth reaching" (fun () ->
            let tally = Tally()

            for seed in seeds do
                overDrawn Decision.decide tally seed surfacesPerSeed |> ignore

            for what, least in mustReach do
                Expect.isGreaterThanOrEqual (tally.TryGetValue what |> snd) least what)

        testCase "a row this build does not have and a row that was never written answer alike" (fun () ->
            let rng = Random 20261231

            for surface in drawnSurfaces rng surfacesPerSeed do
                let rules = {
                    Draw.headRules rng with
                        DevelopmentBuild = false
                }

                let without =
                    CorpusTests.validated {
                        surface.Surface with
                            Rows = surface.Surface.Rows |> List.filter (not << _.Exposure.DevelopmentOnly)
                    }

                for request in Draw.requestHeads rng surface.Surface do
                    let answer surface =
                        Decision.head rules surface request
                        |> Result.map (fun matched -> matched.Method, matched.Row, matched.Captures)

                    Expect.equal (answer surface) (answer without) (sprintf "%A over %A" request surface))

        for mistake, library in
            [
                "that counts a request before it admits the caller", countingBeforeAdmitting
                "that decodes a target before it reads it", decodingFirst
                "that shows every row in every build", showingEveryRow
                "that admits under another scope", ignoringTheScope
                "that refuses what is not good on a public row", refusingOnEveryRow
            ] do
            testCase (sprintf "a library %s fails the comparison" mistake) (fun () ->
                Expect.isNonEmpty (overDrawn library (Tally()) seeds.Head 1000) "it disagrees with the oracle")
    ]
