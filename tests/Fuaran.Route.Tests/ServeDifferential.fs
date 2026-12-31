// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Test family `Proofs.Serve`. The body reader a handler is given hands on what the oracle extracted from
/// `proofs/BodyModel.fst` hands on, over drawn limits, pieces and answers. And the shipped serve function runs a handler
/// exactly where the oracle extracted from `proofs/DecisionModel.fst` answers serve, and answers every other request
/// as the specification says, over drawn surfaces, requests, bodies and handlers. The library is passed in to both, so
/// copies with a mistake in them can be shown to fail.
module Fuaran.Route.Tests.ServeDifferential

open System
open System.Buffers
open System.Runtime.InteropServices
open System.Threading.Tasks
open Expecto
open Fuaran.Route
open Fuaran.Route.Tests.Differential
open Fuaran.Route.Tests.DecisionDifferential
open Fuaran.Route.Tests.Served

(* ---- the reader ---- *)

/// What happens to a reader: a read, for which the server has a piece of this length or the end, or an answer.
[<RequireQualifiedAccess>]
type private Act =
    | Reads of length: int option
    | Answered

/// What a read was told. A piece is named by the place of its read, so a piece that is not the one that came is seen.
[<RequireQualifiedAccess>]
type private ReadTold =
    | Piece of number: int * length: int
    | End
    | Stopped

/// What each read was told, and whether the request was refused.
type private Reader = uint64 -> Act list -> ReadTold list * bool

/// A piece with a length and no bytes behind it, so that the longest there can be costs nothing.
type private Sized(number: int, length: int) =
    inherit MemoryManager<byte>()
    member _.Number = number
    override this.Memory = this.CreateMemory length

    override _.GetSpan() = Span<byte>.Empty

    override _.Pin _ = failwith "a piece is not pinned here"
    override _.Unpin() = ()
    override _.Dispose(_: bool) = ()

let private oneRow (bodyBytes: uint64) =
    CorpusTests.validated {
        Rows = [
            {
                Corpus.row
                    (Kind.Raw {
                        Methods = Set.singleton Method.Post
                        Pattern = [ Segment.Literal "in" ]
                    })
                    (Requirement.Public "a test") with
                    Limits = {
                        BodyBytes = bodyBytes
                        Flood = None
                        TimeMilliseconds = 1000u
                    }
            }
        ]
        ReservedPrefixes = []
    }

let private headerLimit: HeaderLimit = { Fields = 10u; Characters = 100u }

let private openRules: HeadRules = {
    Hosts = [ "app.example" ]
    Headers = {
        Api = headerLimit
        Page = headerLimit
        Asset = headerLimit
        Inbound = headerLimit
    }
    DevelopmentBuild = false
}

let private nobody: Stages<string, int, string> = {
    Identify = fun _ -> async.Return Identity.Anonymous
    IsCrossSite = fun _ -> async.Return false
    Narrow = fun _ _ -> async.Return 0
    Admit = fun _ _ _ -> async.Return Admittance.Refused
    IsWithinFloodLimit = fun _ _ _ _ -> async.Return true
}

/// The shipped reader, as a handler of a served request is given it. The reads are done one after another from here, so
/// each is seen even where the handler has been ended.
let private shippedReader: Reader =
    fun limit acts ->
        let mutable coming = None
        let given = TaskCompletionSource<RequestBody>()
        let answer = TaskCompletionSource<Response>()

        let served =
            bindAll (oneRow limit) (fun _ _ -> never) (fun _ _ body ->
                given.SetResult body
                Async.AwaitTask answer.Task)

        let response =
            Serve.request
                {
                    Rules = openRules
                    Stages = nobody
                    AskApproval = fun _ -> never
                    Record = fun _ -> async.Return()
                    Failed = fun _ -> async.Return()
                    Time = ManualTime()
                }
                served
                {
                    Head = {
                        Method = "POST"
                        Target = "/in"
                        Headers = [
                            {
                                Field = "Host"
                                Content = "app.example"
                            }
                        ]
                        UnannouncedBody = false
                    }
                    ReadPiece = fun () -> async { return coming }
                }
            |> Async.StartAsTask

        let body = Async.AwaitTask given.Task |> within

        let told = [
            for number, act in List.indexed acts do
                match act with
                | Act.Answered ->
                    answer.TrySetResult(answerOf 200 "") |> ignore
                    Async.AwaitTask response |> within |> ignore
                | Act.Reads length ->
                    coming <-
                        length
                        |> Option.map (fun length -> Memory.op_Implicit (new Sized(number, length)).Memory)

                    match within (body.Read()) with
                    | BodyRead.Piece piece ->
                        let mutable sized = Unchecked.defaultof<Sized>

                        if MemoryMarshal.TryGetMemoryManager<byte, Sized>(piece, &sized) then
                            ReadTold.Piece(sized.Number, piece.Length)
                        else
                            failtest "a piece that no server gave"
                    | BodyRead.End -> ReadTold.End
                    | BodyRead.Stopped -> ReadTold.Stopped
        ]

        answer.TrySetResult(answerOf 200 "") |> ignore
        told, (Async.AwaitTask response |> within).Status = 413

let private oracleReader: Reader =
    fun limit acts ->
        let said =
            acts
            |> List.mapi (fun number act ->
                match act with
                | Act.Answered -> BodyModel.Answered
                | Act.Reads None -> BodyModel.Reads RouteModel.ONone
                | Act.Reads(Some length) ->
                    BodyModel.Reads(
                        RouteModel.OSome {
                            content = number
                            size = bigint length
                        }
                    ))
            |> BodyModel.told_of (BodyModel.Open(bigint limit))

        said
        |> List.choose (fun said ->
            match said with
            | BodyModel.SPiece piece -> Some(ReadTold.Piece(piece.content, int piece.size))
            | BodyModel.SEnd -> Some ReadTold.End
            | BodyModel.SPastLimit
            | BodyModel.SStopped -> Some ReadTold.Stopped
            | BodyModel.SNothing -> None),
        List.contains BodyModel.SPastLimit said

let private drawnActs (rng: Random) : uint64 * Act list =
    let longest = Int32.MaxValue
    let isLarge = Draw.onceIn rng 3

    let limit =
        if isLarge then
            Draw.oneOf rng [
                uint64 longest - 1UL
                uint64 longest
                uint64 longest + 1UL
                2UL * uint64 longest
                uint64 UInt32.MaxValue
                uint64 UInt32.MaxValue + 1UL
                UInt64.MaxValue - 1UL
                UInt64.MaxValue
            ]
        else
            uint64 (rng.Next 12)

    let acts = [
        for _ in 0 .. rng.Next 7 do
            match rng.Next 12 with
            | 0 -> Act.Answered
            | 1 -> Act.Reads None
            | 2 -> Act.Reads(Some 0)
            | _ when isLarge -> Act.Reads(Some(Draw.oneOf rng [ 1; longest - 1; longest ]))
            | _ -> Act.Reads(Some(rng.Next 6))
    ]

    limit, acts

let private overActs (reader: Reader) (tally: Tally) (seed: int) (count: int) : string list =
    let rng = Random seed

    [
        for _ in 1..count do
            let limit, acts = drawnActs rng
            let told, refused = oracleReader limit acts

            let handed =
                told
                |> List.sumBy (fun told ->
                    match told with
                    | ReadTold.Piece(_, length) -> uint64 length
                    | _ -> 0UL)

            if refused then
                reach tally "refused"

            if refused && limit = 0UL then
                reach tally "refused under a limit of zero"

            if handed = limit && handed > 0UL then
                reach tally "handed on up to the limit exactly"

            if handed > uint64 UInt32.MaxValue then
                reach tally "handed on more than 32 bits can count"

            if limit = UInt64.MaxValue && handed > 0UL then
                reach tally "under the largest limit"

            for told in told do
                match told with
                | ReadTold.Piece(_, 0) -> reach tally "an empty piece handed on"
                | ReadTold.Piece(_, Int32.MaxValue) -> reach tally "the longest piece handed on"
                | _ -> ()

            for act, next in List.pairwise acts do
                match act, next with
                | Act.Reads None, Act.Reads(Some _) -> reach tally "read after the end"
                | Act.Answered, Act.Reads(Some _) -> reach tally "read after the answer"
                | _ -> ()

            if
                refused
                && List.last told = ReadTold.Stopped
                && List.length (List.filter ((=) ReadTold.Stopped) told) > 1
            then
                reach tally "read after the refusal"

            let found = reader limit acts

            if found <> (told, refused) then
                sprintf "limit %d, %A: library %A, oracle %A" limit acts found (told, refused)
    ]

/// Copies of the reader, each with a mistake: what is done with a piece that is larger than what is left.
let private mistakenReader (onLarger: uint64 -> int * int -> ReadTold * uint64 * bool) : Reader =
    fun limit acts ->
        let mutable left = limit
        let mutable refused = false
        let mutable ending = None

        let told = [
            for number, act in List.indexed acts do
                match act, ending with
                | Act.Answered, _ -> ending <- Some ReadTold.Stopped
                | Act.Reads _, Some said -> said
                | Act.Reads None, None ->
                    ending <- Some ReadTold.End
                    ReadTold.End
                | Act.Reads(Some length), None when uint64 length <= left ->
                    left <- left - uint64 length
                    ReadTold.Piece(number, length)
                | Act.Reads(Some length), None ->
                    let said, rest, isRefused = onLarger left (number, length)
                    left <- rest
                    refused <- isRefused

                    if isRefused then
                        ending <- Some ReadTold.Stopped

                    said
        ]

        told, refused

(* ---- serving ---- *)

/// The status each thing told is answered with, as section 12.3 of the specification has it.
let statusOf (told: Told) : int =
    match told with
    | Told.BadRequest -> 400
    | Told.SignIn -> 401
    | Told.Forbidden -> 403
    | Told.NotFound -> 404
    | Told.MethodNotAllowed _ -> 405
    | Told.BodyTooLarge -> 413
    | Told.TooManyRequests -> 429
    | Told.HeadersTooLarge -> 431
    | Told.Failed -> 500
    | Told.TimedOut -> 503

/// What has to be found, by the verdict of the model's oracle and the order of section 12.5.
let private expectedOf (case: Case<string, int, int>) : Found<string, int> =
    let question = {
        Surface = case.Surface
        Rules = case.Rules
        Stages = case.Stages
        Request = case.Request
    }

    let reached = rowReached question
    let verdict, _ = expected question
    let rowAt (row: int) = case.Surface.Surface.Rows.[row]

    let refused ran verdict (refused: Refused) = {
        Ran = ran
        Status = statusOf refused.Told
        Headers =
            match refused.Told with
            | Told.MethodNotAllowed allowed -> [
                {
                    Field = "Allow"
                    Content = String.Join(", ", allowed |> Seq.map Method.write)
                }
              ]
            | _ -> []
        Body = ""
        Noted = {
            Row = reached
            Verdict = verdict
            Outcome = ServeOutcome.Refused refused
        }
    }

    let answered ran verdict status body = {
        Ran = ran
        Status = status
        Headers = []
        Body = body
        Noted = {
            Row = reached
            Verdict = Some verdict
            Outcome = ServeOutcome.Answered
        }
    }

    /// A refusal while the request was served.
    let whileServed ran verdict reason told =
        refused ran verdict {
            Reason = reason
            Told =
                if (rowAt reached.Value).Exposure.DevelopmentOnly then
                    Told.NotFound
                else
                    told
        }

    /// The pieces the oracle hands on under the row's limit, and whether it refuses the body.
    let handedOn row (pieces: string list) =
        let said, isPast =
            oracleReader (rowAt row).Limits.BodyBytes [
                for piece in pieces do
                    Act.Reads(Some piece.Length)

                Act.Reads None
            ]

        said
        |> List.choose (fun said ->
            match said with
            | ReadTold.Piece(number, _) -> Some pieces.[number]
            | _ -> None),
        isPast

    match verdict with
    | Observed.Answered.Refused why when reached.IsNone -> refused None (Some ServeVerdict.Refused) why
    | Observed.Answered.Refused why when
        List.contains why.Reason [ Reason.BodyNotTaken; Reason.TooManyHeaders; Reason.HeaderTooLarge ]
        ->
        refused None (Some ServeVerdict.Refused) why
    | _ when (rowAt reached.Value).Limits.TimeMilliseconds = 0u ->
        whileServed None None Reason.TimeLimitReached Told.TimedOut
    | Observed.Answered.Refused why -> refused None (Some ServeVerdict.Refused) why
    | Observed.Answered.NeedsApproval _ -> answered None ServeVerdict.NeedsApproval 202 "asked"
    | Observed.Answered.Serve(caller, matched) ->
        let ran read =
            Some {
                Row = matched.Row
                Caller = caller
                Read = read
            }

        let serve = Some ServeVerdict.Serve
        let isInbound = (rowAt matched.Row).Kind.IsInbound
        let read, isPast = handedOn matched.Row case.Pieces

        let pastLimit ran =
            whileServed ran serve Reason.BodyPastLimit Told.BodyTooLarge

        // An inbound row's handler reads what the verifier was given, as one piece.
        let read = if isInbound then [ String.concat "" read ] else read

        if isInbound && isPast then
            pastLimit None
        elif isInbound && case.Verified <> Some true then
            whileServed None serve Reason.NotVerified Told.Forbidden
        else
            match case.Handling with
            | Handling.Reads when isPast -> pastLimit (ran read)
            | Handling.Reads -> answered (ran read) ServeVerdict.Serve 200 (String.concat "" read)
            | Handling.IgnoresTheBody -> answered (ran []) ServeVerdict.Serve 200 ""
            | Handling.Raises -> whileServed (ran []) serve Reason.ServingFailed Told.Failed
            | Handling.RunsOutOfTime -> whileServed (ran []) serve Reason.TimeLimitReached Told.TimedOut

let private tallyFound (tally: Tally) (case: Case<_, _, _>) (found: Found<_, _>) =
    match found.Noted.Verdict with
    | Some verdict -> reach tally ("verdict: " + caseOf verdict)
    | None -> reach tally "ended before a verdict"

    match found.Noted.Outcome with
    | ServeOutcome.Refused refused ->
        reach tally ("refused: " + caseOf refused.Reason)
        reach tally ("told: " + caseOf refused.Told)

        let ofServing = [
            Reason.BodyPastLimit
            Reason.NotVerified
            Reason.TimeLimitReached
            Reason.ServingFailed
        ]

        if refused.Told = Told.NotFound && List.contains refused.Reason ofServing then
            reach tally ("told nothing by a row of a development build: " + caseOf refused.Reason)
    | outcome -> reach tally ("outcome: " + caseOf outcome)

    match found.Ran, found.Noted.Row with
    | Some ran, Some row ->
        reach tally ("ran: " + caseOf case.Handling)

        if not ran.Read.IsEmpty && case.Surface.Surface.Rows.[row].Kind.IsInbound then
            reach tally "ran: an inbound row's handler, which read what was verified"
    | _ -> ()

    if found.Ran.IsNone && found.Noted.Verdict = Some ServeVerdict.Serve then
        reach tally "admitted, and refused before the handler"

/// The kinds that serving treats as any other, half of them made inbound, which it does not.
let private moreInbound (rng: Random) (kind: Kind) : Kind =
    match kind with
    | Kind.Contract matching
    | Kind.Session matching
    | Kind.Page matching when Draw.onceIn rng 2 -> Kind.Inbound matching
    | other -> other

let private drawnCases (seed: int) (count: int) : Case<string, int, int> seq =
    let rng = Random seed

    seq {
        for drawn in drawnSurfaces rng count do
            let changed = {
                drawn.Surface with
                    Rows = [
                        for row in drawn.Surface.Rows ->
                            {
                                row with
                                    Kind = moreInbound rng row.Kind
                                    Limits = {
                                        row.Limits with
                                            TimeMilliseconds = Draw.oneOf rng [ 0u; 1u; 1000u; 1000u; UInt32.MaxValue ]
                                    }
                            }
                    ]
            }

            let surface =
                match Surface.validate RawRows.Allowed changed with
                | Ok valid -> valid
                | Error _ -> drawn

            let rules = Draw.headRules rng

            for request in Draw.requestHeads rng surface.Surface ->
                {
                    Surface = surface
                    Rules = rules
                    Stages = Draw.stages rng
                    Request = request
                    Pieces = [ for _ in 1 .. rng.Next 5 -> String('b', rng.Next 6) ]
                    Verified = Some(Draw.onceIn rng 2)
                    Handling =
                        Draw.oneOf rng [
                            Handling.Reads
                            Handling.Reads
                            Handling.IgnoresTheBody
                            Handling.Raises
                            Handling.RunsOutOfTime
                        ]
                }
    }

let private overDrawn (library: Library<string, int, int>) (seed: int) (count: int) : string list = [
    for case in drawnCases seed count do
        let expected = expectedOf case
        let found = serve library case

        if found <> expected then
            sprintf "%A: library %A, expected %A" case.Request found expected
]

let private surfacesPerSeed = 1500

let private mustReach = [
    for verdict in Reflection.FSharpType.GetUnionCases typeof<ServeVerdict> do
        "verdict: " + verdict.Name, 100
    for reason in Reflection.FSharpType.GetUnionCases typeof<Reason> do
        "refused: " + reason.Name, 10
    for told in Reflection.FSharpType.GetUnionCases typeof<Told> do
        "told: " + told.Name, 10
    for reason in [ "BodyPastLimit"; "NotVerified"; "TimeLimitReached"; "ServingFailed" ] do
        "told nothing by a row of a development build: " + reason, 5
    for handling in Reflection.FSharpType.GetUnionCases typeof<Handling> do
        "ran: " + handling.Name, 100
    "ran: an inbound row's handler, which read what was verified", 20
    "admitted, and refused before the handler", 20
    "ended before a verdict", 20
    "outcome: Answered", 100
]

(* ---- perturbed serve functions ---- *)

let private admitting (answer: Admittance -> Admittance) : Library<string, int, int> =
    fun host served request ->
        Serve.request
            {
                host with
                    Stages = {
                        host.Stages with
                            Admit =
                                fun principal scope requirement -> async {
                                    let! admittance = host.Stages.Admit principal scope requirement
                                    return answer admittance
                                }
                    }
            }
            served
            request

/// The handler runs where the caller was refused.
let private servingTheRefused =
    admitting (fun admittance ->
        if admittance = Admittance.Refused then
            Admittance.Admitted
        else
            admittance)

/// The handler runs where approval is needed.
let private servingUnapproved =
    admitting (fun admittance ->
        if admittance = Admittance.NeedsApproval then
            Admittance.Admitted
        else
            admittance)

/// The body is cut to ten bytes, the limit drawn here, and is not refused.
let private cuttingTheBody: Library<string, int, int> =
    fun host served request ->
        let mutable left = 10

        Serve.request host served {
            request with
                ReadPiece =
                    fun () -> async {
                        let! piece = request.ReadPiece()

                        return
                            piece
                            |> Option.map (fun piece ->
                                let piece = piece.Slice(0, min left piece.Length)
                                left <- left - piece.Length
                                piece)
                    }
        }

/// A request that failed is answered as one that nothing was found for.
let private hidingAFailure: Library<string, int, int> =
    fun host served request -> async {
        let! response = Serve.request host served request

        return
            if response.Status = 500 then
                Response.ofTold Told.NotFound
            else
                response
    }

/// Why a request was refused is answered to the client.
let private tellingTheReason: Library<string, int, int> =
    fun host served request -> async {
        let mutable why = ""

        let! response =
            Serve.request
                {
                    host with
                        Record =
                            fun record -> async {
                                match record.Outcome with
                                | ServeOutcome.Refused refused -> why <- caseOf refused.Reason
                                | _ -> ()

                                do! host.Record record
                            }
                }
                served
                request

        return
            if response.Status >= 400 then
                {
                    response with
                        Body = ResponseBody.Whole(bytesOf ("refused: " + why))
                }
            else
                response
    }

let tests =
    testList "Proofs.Serve" [
        for seed in seeds do
            testCase
                (sprintf "the oracle and the reader a handler is given agree over drawn limits and pieces, seed %d" seed)
                (fun () -> none (overActs shippedReader (Tally()) seed 5000))

        testCase "the drawn limits and pieces reach every case worth reaching" (fun () ->
            let tally = Tally()

            for seed in seeds do
                none (overActs oracleReader tally seed 5000)

            for what in
                [
                    "refused"
                    "refused under a limit of zero"
                    "handed on up to the limit exactly"
                    "handed on more than 32 bits can count"
                    "under the largest limit"
                    "an empty piece handed on"
                    "the longest piece handed on"
                    "read after the end"
                    "read after the answer"
                    "read after the refusal"
                ] do
                Expect.isGreaterThanOrEqual (tally.TryGetValue what |> snd) 50 what)

        for mistake, onLarger in
            [
                "that hands on the piece that goes past the limit",
                fun _ (number, length) -> ReadTold.Piece(number, length), 0UL, true
                "that hands on the part of a piece that fits",
                fun left (number, _) -> ReadTold.Piece(number, int left), 0UL, true
                "that leaves a piece out and reads on", fun left _ -> ReadTold.End, left, false
                "that ends a body at the limit and refuses nothing", fun _ _ -> ReadTold.End, 0UL, false
            ] do
            testCase (sprintf "a reader %s fails the comparison" mistake) (fun () ->
                Expect.isNonEmpty
                    (overActs (mistakenReader onLarger) (Tally()) seeds.Head 1000)
                    "it disagrees with the oracle")

        testCase "a copy of the reader with no mistake passes the comparison" (fun () ->
            none (overActs (mistakenReader (fun left _ -> ReadTold.Stopped, left, true)) (Tally()) seeds.Head 1000))

        for seed in seeds do
            testCase
                (sprintf
                    "a handler runs where the oracle answers serve and nowhere else, over drawn requests, seed %d"
                    seed)
                (fun () -> none (overDrawn Serve.request seed surfacesPerSeed))

        testCase "the drawn requests reach every verdict, every reason and everything told" (fun () ->
            let tally = Tally()

            for seed in seeds do
                for case in drawnCases seed surfacesPerSeed do
                    tallyFound tally case (expectedOf case)

            for what, least in mustReach do
                Expect.isGreaterThanOrEqual (tally.TryGetValue what |> snd) least what)

        testCase "over the corpus, a handler runs where the decision is to serve and nowhere else" (fun () ->
            let mutable served = 0
            let mutable others = 0

            for vector in Corpus.decisions.Value do
                let surface = CorpusTests.validated vector.Surface

                let found =
                    Served.serve Serve.request {
                        Surface = surface
                        Rules = vector.Rules
                        Stages = vector.Stages
                        Request = vector.Request
                        Pieces = []
                        Verified = Some true
                        Handling = Handling.IgnoresTheBody
                    }

                match vector.Verdict with
                | Observed.Answered.Serve(caller, matched) ->
                    served <- served + 1

                    Expect.equal
                        found.Ran
                        (Some {
                            Row = matched.Row
                            Caller = caller
                            Read = []
                        })
                        vector.Name
                | Observed.Answered.NeedsApproval _ ->
                    others <- others + 1
                    Expect.equal (found.Ran, found.Status) (None, 202) vector.Name
                | Observed.Answered.Refused refused ->
                    others <- others + 1
                    Expect.equal (found.Ran, found.Status) (None, statusOf refused.Told) vector.Name

            Expect.isGreaterThan served 5 "requests that are served"
            Expect.isGreaterThan others 5 "requests that are not")

        for mistake, library in
            [
                "that runs the handler for a caller who was refused", servingTheRefused
                "that runs the handler where approval is needed", servingUnapproved
                "that cuts a body to the limit", cuttingTheBody
                "that hides a failure", hidingAFailure
                "that tells a client the reason", tellingTheReason
            ] do
            testCase (sprintf "a serve function %s fails the comparison" mistake) (fun () ->
                Expect.isNonEmpty (overDrawn library seeds.Head 500) "it is not what is expected")
    ]
