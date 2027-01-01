// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Test family `Serve`: what the corpus of servings and the drawn requests cannot say. The time limit against a handler
/// that will not stop, one answer and one record whatever comes late, a reader that closes, what raises, a client that
/// goes away, and a body that is pushed.
module Fuaran.Route.Tests.ServeTests

open System
open System.Threading
open System.Threading.Tasks
open Expecto
open Microsoft.FSharp.Reflection
open Fuaran.Route
open Fuaran.Route.Tests.Served

(* ---- one row, and a host that notes what it is handed ---- *)

/// A text that a request holds wherever it can, and that nothing noted or refused may hold.
let private secret = "s3cret"

let private kind (isInbound: bool) =
    let matching = {
        Methods = set [ Method.Post; Method.Head ]
        Pattern = [ Segment.Literal "in"; Segment.Capture("", "id", Capture.Text, "") ]
    }

    if isInbound then
        Kind.Inbound matching
    else
        Kind.Raw matching

let private limits: Limits = {
    BodyBytes = 10UL
    Flood = None
    TimeMilliseconds = 1000u
}

let private surfaceOf (row: Row<string>) =
    CorpusTests.validated {
        Rows = [ row ]
        ReservedPrefixes = []
    }

let private plainRow: Row<string> = {
    Corpus.row (kind false) (Requirement.Required "write") with
        Limits = limits
}

let private inboundRow: Row<string> = {
    Corpus.row (kind true) (Requirement.Required "write") with
        Limits = limits
}

let private withTime (milliseconds: uint32) (row: Row<string>) = {
    row with
        Limits = {
            row.Limits with
                TimeMilliseconds = milliseconds
        }
}

let private withBody (bytes: uint64) (row: Row<string>) = {
    row with
        Limits = { row.Limits with BodyBytes = bytes }
}

let private admitted: Stages<string, string, string> = {
    Identify = fun _ -> async.Return(Identity.Identified secret)
    IsCrossSite = fun _ -> async.Return false
    Narrow = fun _ _ -> async.Return secret
    Admit = fun _ _ _ -> async.Return Admittance.Admitted
    IsWithinFloodLimit = fun _ _ _ _ -> async.Return true
}

let private headerLimit: HeaderLimit = { Fields = 10u; Characters = 100u }

let private head: RequestHead = {
    Method = "POST"
    Target = sprintf "/in/%s?q=%s" secret secret
    Headers = [
        {
            Field = "Host"
            Content = "app.example"
        }
        { Field = "X-Key"; Content = secret }
    ]
    UnannouncedBody = false
}

/// What a host was handed, and the clock it goes by.
type private Handed() =
    let gate = obj ()
    let records = ResizeArray<ServeRecord<string>>()
    let failures = ResizeArray<exn>()
    let recorded = new SemaphoreSlim(0)
    let failed = new SemaphoreSlim(0)
    member _.Time = ManualTime()

    member _.Record(record: ServeRecord<string>) = async {
        lock gate (fun () -> records.Add record)
        recorded.Release() |> ignore
    }

    member _.Failed(why: exn) = async {
        lock gate (fun () -> failures.Add why)
        failed.Release() |> ignore
    }

    /// The next record, waited for.
    member _.NextRecord() =
        recorded.WaitAsync 60000
        |> Async.AwaitTask
        |> within
        |> fun came -> Expect.isTrue came "a record came"

        lock gate (fun () -> records.[records.Count - 1])

    member _.NextFailure() =
        failed.WaitAsync 60000
        |> Async.AwaitTask
        |> within
        |> fun came -> Expect.isTrue came "a failure came"

        lock gate (fun () -> failures.[failures.Count - 1])

    member _.RecordCount = lock gate (fun () -> records.Count)
    member _.FailureCount = lock gate (fun () -> failures.Count)

let private hostOf (time: TimeProvider) (handed: Handed) : ServeHost<string, string, string> = {
    Rules = {
        Hosts = [ "app.example" ]
        Headers = {
            Api = headerLimit
            Page = headerLimit
            Asset = headerLimit
            Inbound = headerLimit
        }
        DevelopmentBuild = true
    }
    Stages = admitted
    AskApproval = fun _ -> async.Return askedForApproval
    Record = handed.Record
    Failed = handed.Failed
    Time = time
}

let private staged (stages: Stages<string, string, string>) (host: ServeHost<string, string, string>) = {
    host with
        Stages = stages
}

/// Stages by which every request waits for approval, and what asks for it.
let private waitingFor approval (host: ServeHost<string, string, string>) = {
    host with
        AskApproval = approval
        Stages = {
            admitted with
                Admit = fun _ _ _ -> async.Return Admittance.NeedsApproval
        }
}

let private bound (row: Row<string>) verifier handler =
    bindAll (surfaceOf row) verifier (fun _ -> handler)

let private notAsked _ _ = async { return failwith "the verifier was asked" }

let private asked (pieces: string list) : ServerRequest = {
    Head = head
    ReadPiece = piecesOf pieces
}

let private refusedAs (reason: Reason) (told: Told) =
    ServeOutcome.Refused { Reason = reason; Told = told }

let private afterTime (milliseconds: float) = TimeSpan.FromMilliseconds milliseconds

/// Wait, without a clock, until something another thread does has been done.
let private until (what: string) (isDone: unit -> bool) =
    Expect.isTrue (SpinWait.SpinUntil(isDone, 60000)) what

/// Serve in the background, so that the test can move the clock.
let private start host served request =
    Serve.request host served request |> Async.StartAsTask

let private answerTo (serving: Task<Response>) = Async.AwaitTask serving |> within

let private timeTests =
    testList "time" [
        testCase "a wait for something that never comes fails its test" (fun () ->
            // Not zero, since work that has not begun to wait does end when it is cancelled.
            Expect.throwsT<AssertException>
                (fun () -> endsWithin 50 never<unit>)
                "it is not waited for to be cancelled")

        testCase "a handler that ignores its cancellation and never answers is answered for at the limit" (fun () ->
            let handed = Handed()
            let time = ManualTime()
            let isRunning = TaskCompletionSource()

            let served =
                bound plainRow notAsked (fun _ _ ->
                    isRunning.SetResult()
                    never)

            let serving = start (hostOf time handed) served (asked [])
            isRunning.Task |> Async.AwaitTask |> within
            time.Advance(afterTime 999.)
            Expect.isFalse serving.IsCompleted "not before the limit"
            time.Advance(afterTime 1.)
            Expect.equal (answerTo serving).Status 503 "at the limit"
            let record = handed.NextRecord()
            Expect.equal record.Outcome (refusedAs Reason.TimeLimitReached Told.TimedOut) "the reason"
            Expect.equal record.Verdict (Some ServeVerdict.Serve) "it had been admitted"
            Expect.equal record.Elapsed (afterTime 1000.) "the time taken"
            Expect.equal time.Waiting 0 "no timer is left")

        testCase "a handler that never gives its thread back holds no answer" (fun () ->
            let handed = Handed()
            let time = ManualTime()
            use isRunning = new ManualResetEventSlim()
            use letGo = new ManualResetEventSlim()

            let served =
                bound plainRow notAsked (fun _ _ ->
                    isRunning.Set()
                    letGo.Wait()
                    async.Return(answerOf 200 "late"))

            let serving = start (hostOf time handed) served (asked [])
            isRunning.Wait()
            time.Advance(afterTime 1000.)
            Expect.equal (answerTo serving).Status 503 "answered while the handler still held its thread"
            letGo.Set())

        testCase "a handler that answers or raises late changes nothing, and is noted once" (fun () ->
            for isAnswer in [ true; false ] do
                let handed = Handed()
                let time = ManualTime()
                let isRunning = TaskCompletionSource()
                let late = TaskCompletionSource<Response>()
                let isOver = TaskCompletionSource()

                let served =
                    bound plainRow notAsked (fun _ _ ->
                        isRunning.SetResult()

                        // Run apart from the cancellation of the request, so that it does come to an end.
                        Async.StartAsTask(
                            async {
                                try
                                    return! Async.AwaitTask late.Task
                                finally
                                    isOver.SetResult()
                            },
                            cancellationToken = CancellationToken.None
                        )
                        |> Async.AwaitTask)

                let serving = start (hostOf time handed) served (asked [])
                isRunning.Task |> Async.AwaitTask |> within
                time.Advance(afterTime 1000.)
                Expect.equal (answerTo serving).Status 503 "the one answer"

                if isAnswer then
                    late.SetResult(answerOf 200 "late")
                else
                    late.SetException(InvalidOperationException "late")

                isOver.Task |> Async.AwaitTask |> within
                handed.NextRecord() |> ignore
                Expect.equal (answerTo serving).Status 503 "still the one answer"
                Expect.equal (handed.RecordCount, handed.FailureCount) (1, 0) "one record, and no failure")

        testCase "what a handler raises late is observed" (fun () ->
            let unobserved = ResizeArray<exn>()

            let note (args: UnobservedTaskExceptionEventArgs) =
                lock unobserved (fun () ->
                    if string args.Exception |> _.Contains("raised late and seen") then
                        unobserved.Add args.Exception)

            let handler =
                EventHandler<UnobservedTaskExceptionEventArgs>(fun _ args -> note args)

            TaskScheduler.UnobservedTaskException.AddHandler handler

            try
                for _ in 1..20 do
                    let time = ManualTime()
                    use isRunning = new ManualResetEventSlim()
                    use letGo = new ManualResetEventSlim()
                    let isOver = TaskCompletionSource()

                    let served =
                        bound plainRow notAsked (fun _ _ ->
                            isRunning.Set()
                            letGo.Wait()
                            isOver.SetResult()
                            failwith "raised late and seen")

                    let serving = start (hostOf time (Handed())) served (asked [])
                    isRunning.Wait()
                    time.Advance(afterTime 1000.)
                    answerTo serving |> ignore
                    letGo.Set()
                    isOver.Task |> Async.AwaitTask |> within

                for _ in 1..3 do
                    GC.Collect()
                    GC.WaitForPendingFinalizers()

                Expect.isEmpty (lock unobserved (fun () -> List.ofSeq unobserved)) "nothing was left unobserved"
            finally
                TaskScheduler.UnobservedTaskException.RemoveHandler handler)

        testCase "a limit of zero asks nothing, and the largest limit serves, by the system's clock too" (fun () ->
            for time in [ ManualTime() :> TimeProvider; TimeProvider.System ] do
                let handed = Handed()

                let raising _ = async { return failwith "a stage was asked" }

                let response =
                    Serve.request
                        {
                            hostOf time handed with
                                Stages = { admitted with Identify = raising }
                        }
                        (bound (withTime 0u plainRow) notAsked (fun _ _ -> failwith "the handler ran"))
                        (asked [])
                    |> within

                Expect.equal response.Status 503 "no time at all"

                Expect.equal
                    (handed.NextRecord().Outcome)
                    (refusedAs Reason.TimeLimitReached Told.TimedOut)
                    "the reason, and not a failure"

                let response =
                    Serve.request
                        (hostOf time handed)
                        (bound (withTime UInt32.MaxValue plainRow) notAsked (fun _ _ -> async.Return(answerOf 200 "")))
                        (asked [])
                    |> within

                Expect.equal response.Status 200 "4294967295 milliseconds")

        testCase "the time covers a stage, the approval, the body and a verifier" (fun () ->
            let host = hostOf TimeProvider.System (Handed())
            let isReached = ref (TaskCompletionSource())

            let stuck () = async {
                isReached.Value.SetResult()
                return! never
            }

            let readsAll _ (body: RequestBody) = async {
                do! readInto (ResizeArray()) body
                return answerOf 200 ""
            }

            for what, row, verifier, change, readPiece in
                [
                    "a stage",
                    plainRow,
                    notAsked,
                    staged {
                        admitted with
                            Admit = fun _ _ _ -> stuck ()
                    },
                    None
                    "the approval", plainRow, notAsked, waitingFor (fun _ -> stuck ()), None
                    "the body", plainRow, notAsked, id, Some stuck
                    "the body of an inbound row", inboundRow, notAsked, id, Some stuck
                    "a verifier", inboundRow, (fun _ _ -> stuck ()), id, None
                ] do
                isReached.Value <- TaskCompletionSource()
                let handed = Handed()
                let time = ManualTime()

                let serving =
                    start
                        (change {
                            host with
                                Time = time
                                Record = handed.Record
                        })
                        (bound row verifier readsAll)
                        {
                            Head = head
                            ReadPiece = readPiece |> Option.defaultValue (piecesOf [ "ab" ])
                        }

                isReached.Value.Task |> Async.AwaitTask |> within
                time.Advance(afterTime 1000.)
                Expect.equal (answerTo serving).Status 503 what
                Expect.equal (handed.NextRecord().Outcome) (refusedAs Reason.TimeLimitReached Told.TimedOut) what)

        testCase
            "a handler that looks at its cancellation is ended at the limit, and one that answered is not"
            (fun () ->
                for answers in [ true; false ] do
                    let time = ManualTime()
                    let token = TaskCompletionSource<CancellationToken>()

                    let served =
                        bound plainRow notAsked (fun _ _ -> async {
                            let! own = Async.CancellationToken
                            token.SetResult own

                            if answers then return answerOf 200 "" else return! never
                        })

                    let serving = start (hostOf time (Handed())) served (asked [])
                    let token = Async.AwaitTask token.Task |> within

                    if not answers then
                        time.Advance(afterTime 1000.)

                    answerTo serving |> ignore
                    time.Advance(afterTime 5000.)
                    Expect.equal token.IsCancellationRequested (not answers) "whether it was told to stop")
    ]

let private bodyTests =
    testList "body" [
        testCase "a body nobody reads is not read, and one read after the answer is not either" (fun () ->
            let mutable reads = 0
            let leaked = TaskCompletionSource<RequestBody>()

            let served =
                bound plainRow notAsked (fun _ body ->
                    leaked.SetResult body
                    async.Return(answerOf 200 ""))

            let response =
                Serve.request (hostOf (ManualTime()) (Handed())) served {
                    Head = head
                    ReadPiece =
                        fun () -> async {
                            reads <- reads + 1
                            return Some(bytesOf "a")
                        }
                }
                |> within

            Expect.equal (response.Status, reads) (200, 0) "answered with no read"
            Expect.equal (within (leaked.Task.Result.Read())) BodyRead.Stopped "a read after the answer"
            Expect.equal reads 0 "the server was not asked")

        testCase
            "an inbound row that needs approval is answered without its body being read or its verifier asked"
            (fun () ->
                let handed = Handed()
                let used = ResizeArray<string>()

                let served =
                    bound
                        inboundRow
                        (fun admission bytes ->
                            used.Add "the verifier"
                            notAsked admission bytes)
                        (fun _ _ ->
                            used.Add "the handler"
                            async.Return(answerOf 200 "served"))

                let host =
                    hostOf (ManualTime()) handed
                    |> waitingFor (fun _ -> async.Return(answerOf 202 "waiting"))

                let response =
                    Serve.request host served {
                        Head = head
                        ReadPiece =
                            fun () ->
                                used.Add "the body"
                                async.Return None
                    }
                    |> within

                // Noted rather than raised: what a verifier or a read raises is answered as a failure and fails no test.
                Expect.equal (List.ofSeq used) [] "nothing of the request was read, verified or handled"
                Expect.equal response.Status 202 "what was asked for approval answered"

                match response.Body with
                | ResponseBody.Whole bytes -> Expect.equal (textOf bytes) "waiting" "with its own body"
                | other -> failtestf "%A" other

                let record = handed.NextRecord()
                Expect.equal record.Verdict (Some ServeVerdict.NeedsApproval) "the verdict"
                Expect.equal record.Outcome ServeOutcome.Answered "answered, and not refused")

        testCase "a handler ended by the limit reads nothing afterwards, and a read that waits is given up" (fun () ->
            let time = ManualTime()
            let leaked = TaskCompletionSource<RequestBody>()
            let readToken = TaskCompletionSource<CancellationToken>()
            let mutable reads = 0

            let served =
                bound plainRow notAsked (fun _ body ->
                    leaked.SetResult body
                    never)

            let serving =
                start (hostOf time (Handed())) served {
                    Head = head
                    ReadPiece =
                        fun () -> async {
                            reads <- reads + 1
                            let! token = Async.CancellationToken
                            readToken.SetResult token
                            do! Async.AwaitTask(Task.Delay(Timeout.Infinite, token))
                            return Some(bytesOf "a")
                        }
                }

            let body = Async.AwaitTask leaked.Task |> within
            let waiting = Async.StartAsTask(body.Read())
            Async.AwaitTask readToken.Task |> within |> ignore
            time.Advance(afterTime 1000.)
            answerTo serving |> ignore
            Expect.isTrue readToken.Task.Result.IsCancellationRequested "the server's read is told to stop"
            Expect.equal (Async.AwaitTask waiting |> within) BodyRead.Stopped "what the waiting read answers"
            Expect.equal (within (body.Read())) BodyRead.Stopped "what a later read answers"
            Expect.equal reads 1 "and the server is not asked again")

        testCase "a piece that comes after the answer is not handed on" (fun () ->
            let time = ManualTime()
            let leaked = TaskCompletionSource<RequestBody>()
            let piece = TaskCompletionSource<ReadOnlyMemory<byte> option>()

            let served =
                bound plainRow notAsked (fun _ body ->
                    leaked.SetResult body
                    never)

            let serving =
                start (hostOf time (Handed())) served {
                    Head = head
                    ReadPiece = fun () -> Async.AwaitTask piece.Task
                }

            let waiting = Async.StartAsTask((Async.AwaitTask leaked.Task |> within).Read())
            time.Advance(afterTime 1000.)
            answerTo serving |> ignore
            piece.SetResult(Some(bytesOf "a"))
            Expect.equal (Async.AwaitTask waiting |> within) BodyRead.Stopped "dropped")

        testCase "a body of very many pieces is read without a deep stack" (fun () ->
            let mutable left = 200000

            let response =
                Serve.request
                    (hostOf (ManualTime()) (Handed()))
                    (bound (withBody UInt64.MaxValue plainRow) notAsked (fun _ body -> async {
                        let read = ResizeArray()
                        do! readInto read body
                        return answerOf 200 (string read.Count)
                    }))
                    {
                        Head = head
                        ReadPiece =
                            fun () -> async {
                                left <- left - 1
                                return if left < 0 then None else Some(bytesOf "a")
                            }
                    }
                |> within

            match response.Body with
            | ResponseBody.Whole bytes -> Expect.equal (textOf bytes) "200000" "every piece"
            | other -> failtestf "%A" other)

        testCase "a body past the limit is refused at that moment, whatever its handler does" (fun () ->
            for keepsRunning in [ true; false ] do
                let handed = Handed()

                let served =
                    bound plainRow notAsked (fun _ body -> async {
                        do! readInto (ResizeArray()) body

                        if keepsRunning then
                            return! never
                        else
                            return answerOf 200 "all is well"
                    })

                let response =
                    Serve.request (hostOf (ManualTime()) handed) served (asked [ "12345"; "123456"; "1" ])
                    |> within

                Expect.equal response.Status 413 "refused, and not a success"

                Expect.equal
                    (handed.NextRecord().Outcome)
                    (refusedAs Reason.BodyPastLimit Told.BodyTooLarge)
                    "the reason")

        testCase "a body that no header told of is refused by a row that takes none, once it is read" (fun () ->
            let row = withBody 0UL plainRow

            let status pieces =
                (Serve.request
                    (hostOf (ManualTime()) (Handed()))
                    (bound row notAsked (fun _ body -> async {
                        do! readInto (ResizeArray()) body
                        return answerOf 200 ""
                    }))
                    (asked pieces)
                 |> within)
                    .Status

            Expect.equal (status []) 200 "no body"
            Expect.equal (status [ "" ]) 200 "a piece with nothing in it"
            Expect.equal (status [ "1" ]) 413 "one byte")

        testCase "a limit that no memory could hold costs none" (fun () ->
            let row = withBody UInt64.MaxValue inboundRow

            let response =
                Serve.request
                    (hostOf (ManualTime()) (Handed()))
                    (bound row (fun _ bytes -> async.Return(textOf bytes = "abcd")) (fun _ body -> async {
                        let read = ResizeArray()
                        do! readInto read body
                        return answerOf 200 (String.concat "|" read)
                    }))
                    {
                        Head = {
                            head with
                                Headers =
                                    {
                                        Field = "Content-Length"
                                        Content = "9999999999999"
                                    }
                                    :: head.Headers
                        }
                        ReadPiece = piecesOf [ "ab"; ""; "cd" ]
                    }
                |> within

            match response.Body with
            | ResponseBody.Whole bytes -> Expect.equal (textOf bytes) "abcd" "what was verified is what is read"
            | other -> failtestf "%A" other)
    ]

/// The response one that failed is given, and what was handed over.
let private failing
    (change: ServeHost<string, string, string> -> ServeHost<string, string, string>)
    row
    verifier
    handler
    =
    let handed = Handed()

    let response =
        Serve.request (change (hostOf (ManualTime()) handed)) (bound row verifier handler) (asked [ "ab" ])
        |> within

    response, handed

let private raisingTests =
    testList "raising" [
        testCase "what raises is refused as a failure, and is handed to the host and to nobody else" (fun () ->
            let raises () = async { return invalidArg "it" (secret + " raised") }
            let answers _ _ = async.Return(answerOf 200 "")

            for what, verdict, change, row, verifier, handler in
                [
                    "a stage",
                    None,
                    staged {
                        admitted with
                            Narrow = fun _ _ -> raises ()
                    },
                    plainRow,
                    notAsked,
                    answers
                    "the approval",
                    Some ServeVerdict.NeedsApproval,
                    waitingFor (fun _ -> raises ()),
                    plainRow,
                    notAsked,
                    answers
                    "a verifier", Some ServeVerdict.Serve, id, inboundRow, (fun _ _ -> raises ()), answers
                    "a handler", Some ServeVerdict.Serve, id, plainRow, notAsked, (fun _ _ -> raises ())
                    "a handler, before it is a computation",
                    Some ServeVerdict.Serve,
                    id,
                    plainRow,
                    notAsked,
                    (fun _ _ -> invalidArg "it" (secret + " raised"))
                    "a handler, through a task",
                    Some ServeVerdict.Serve,
                    id,
                    plainRow,
                    notAsked,
                    (fun _ _ -> Async.AwaitTask(Async.StartAsTask(raises ())))
                ] do
                let response, handed = failing change row verifier handler

                Expect.equal response.Status 500 what

                match response.Body with
                | ResponseBody.Whole bytes -> Expect.isTrue bytes.IsEmpty what
                | other -> failtestf "%A" other

                let record = handed.NextRecord()
                Expect.equal record.Outcome (refusedAs Reason.ServingFailed Told.Failed) what
                Expect.equal record.Verdict verdict what

                // A task that failed reaches a computation in an aggregate, which is what the handler raised then.
                match handed.NextFailure().GetBaseException() with
                | :? ArgumentException as why -> Expect.stringContains why.Message secret what
                | other -> failtestf "%s: %A" what other)

        testCase "a handler that cancels itself is a failure, and not one that is waited for" (fun () ->
            for handler in
                [
                    fun _ _ ->
                        Async.FromContinuations(fun (_, _, cancelled) -> cancelled (OperationCanceledException()))
                    fun _ _ -> Async.AwaitTask(Task.FromCanceled<Response>(CancellationToken true))
                    fun _ _ -> raise (OperationCanceledException())
                ] do
                let response, handed = failing id plainRow notAsked handler
                Expect.equal response.Status 500 "answered without the clock being moved"

                Expect.equal
                    (handed.NextRecord().Outcome)
                    (refusedAs Reason.ServingFailed Told.Failed)
                    "a failure, and no time-out")

        testCase "a read that the server fails raises in the handler" (fun () ->
            let mutable raised = ""

            let served =
                bound plainRow notAsked (fun _ body -> async {
                    try
                        let! _ = body.Read()
                        return answerOf 200 ""
                    with :? IO.IOException as why ->
                        raised <- why.Message
                        return answerOf 400 ""
                })

            let response =
                Serve.request (hostOf (ManualTime()) (Handed())) served {
                    Head = head
                    ReadPiece = fun () -> async { return raise (IO.IOException "reset") }
                }
                |> within

            Expect.equal (response.Status, raised) (400, "reset") "the handler's to answer")

        testCase "a response that cannot be written as one is a failure" (fun () ->
            let withHeader field content : Response = {
                answerOf 200 "" with
                    Headers = [ { Field = field; Content = content } ]
            }

            for response in
                [
                    withHeader "Location" "/a\r\nSet-Cookie: a=b"
                    withHeader "Location" "/a\nb"
                    withHeader "Location" "/a\000b"
                    withHeader "Location" null
                    withHeader "Bad Name" "x"
                    withHeader "Bad:" "x"
                    withHeader "" "x"
                    withHeader null "x"
                    answerOf 99 ""
                    answerOf 101 ""
                    answerOf 600 ""
                    {
                        answerOf 200 "" with
                            Headers = Unchecked.defaultof<_>
                    }
                    {
                        answerOf 200 "" with
                            Body = Unchecked.defaultof<_>
                    }
                    Unchecked.defaultof<_>
                ] do
                let found, handed = failing id plainRow notAsked (fun _ _ -> async.Return response)

                Expect.equal found.Status 500 (sprintf "%A" (box response))
                Expect.isEmpty found.Headers "no header of it"
                handed.NextFailure() |> ignore

            let found, _ =
                failing id plainRow notAsked (fun _ _ -> async.Return(withHeader "Location" "/a b?c=\"d\""))

            Expect.equal found.Status 200 "an ordinary header is given on")
    ]

let private recordTests =
    testList "record" [
        testCase "a sink that raises, that never answers or that holds its thread changes no answer" (fun () ->
            use letGo = new ManualResetEventSlim()

            for record in
                [
                    fun _ -> failwith "the sink raised"
                    fun _ -> async { return failwith "the sink raised" }
                    fun _ -> never
                    fun _ ->
                        letGo.Wait()
                        async.Return()
                ] do
                for isServed in [ true; false ] do
                    let response =
                        Serve.request
                            {
                                hostOf (ManualTime()) (Handed()) with
                                    Record = record
                                    Failed = fun _ -> record Unchecked.defaultof<_>
                            }
                            (bound plainRow notAsked (fun _ _ ->
                                if isServed then
                                    async.Return(answerOf 200 "")
                                else
                                    failwith "the handler raised"))
                            (asked [])
                        |> within

                    Expect.equal response.Status (if isServed then 200 else 500) "the answer"

            letGo.Set())

        testCase "each request is noted once" (fun () ->
            let handed = Handed()
            let host = hostOf (ManualTime()) handed

            let served =
                bound plainRow notAsked (fun admission body -> async {
                    do! readInto (ResizeArray()) body

                    if admission.Matched.Request.Method = "HEAD" then
                        failwith "the handler raised"

                    return answerOf 200 ""
                })

            let requests = [
                for i in 1..200 ->
                    match i % 4 with
                    | 0 -> asked [ "12345678901" ]
                    | 1 -> asked []
                    | 2 -> { asked [] with Head.Method = "HEAD" }
                    | _ -> { asked [] with Head.Target = "/other" }
            ]

            requests
            |> List.map (Serve.request host served)
            |> Async.Parallel
            |> within
            |> ignore

            for _ in requests do
                handed.NextRecord() |> ignore

            Expect.equal handed.RecordCount requests.Length "one record for each"
            Expect.equal handed.FailureCount 50 "one failure for each that raised")

        testCase "a record and a refusal's response hold no text of the request" (fun () ->
            let answers _ (body: RequestBody) = async {
                do! readInto (ResizeArray()) body
                return answerOf 200 ""
            }

            for stages, pieces, handler in
                [
                    admitted, [ secret ], answers
                    admitted, [ secret; secret ], answers
                    admitted, [], (fun _ _ -> failwith secret)
                    {
                        admitted with
                            Admit = fun _ _ _ -> async.Return Admittance.Refused
                    },
                    [],
                    answers
                    {
                        admitted with
                            Admit = fun _ _ _ -> async.Return Admittance.NeedsApproval
                    },
                    [],
                    answers
                ] do
                let handed = Handed()

                let response =
                    Serve.request
                        {
                            hostOf (ManualTime()) handed with
                                Stages = stages
                        }
                        (bound plainRow notAsked handler)
                        (asked pieces)
                    |> within

                let record = handed.NextRecord()
                Expect.equal record.Row (Some plainRow) "the row"
                Expect.isFalse ((sprintf "%A" record).Contains secret) (sprintf "%A" record)
                Expect.isFalse ((sprintf "%A" response.Headers).Contains secret) "the response")

        testCase "the time taken runs to the answer, and not to the end of a pushed body" (fun () ->
            let handed = Handed()
            let time = ManualTime()

            let served =
                bound plainRow notAsked (fun _ _ -> async {
                    time.Advance(afterTime 7.)

                    return {
                        answerOf 200 "" with
                            Body = ResponseBody.Pushed(fun _ -> async { time.Advance(afterTime 5000.) })
                    }
                })

            let response = Serve.request (hostOf time handed) served (asked []) |> within
            Expect.equal (handed.NextRecord().Elapsed) (afterTime 7.) "until the answer"

            match response.Body with
            | ResponseBody.Pushed push -> within (push (fun _ -> async.Return true))
            | other -> failtestf "%A" other

            Expect.equal handed.RecordCount 1 "and the pushing is not timed, noted or refused")

        testCase "a refusal by the head step names the row that made it, and no other does" (fun () ->
            let handed = Handed()

            let noted change =
                Serve.request
                    (hostOf (ManualTime()) handed)
                    (bound (withBody 0UL plainRow) notAsked (fun _ _ -> never))
                    { asked [] with Head = change head }
                |> within
                |> ignore

                let record = handed.NextRecord()
                record.Row.IsSome, record.Outcome

            let header field content (head: RequestHead) = {
                head with
                    Headers = { Field = field; Content = content } :: head.Headers
            }

            for change, isNamed, reason, told in
                [
                    header "Content-Length" "1", true, Reason.BodyNotTaken, Told.BodyTooLarge
                    header "X" (String('x', 200)), true, Reason.HeaderTooLarge, Told.HeadersTooLarge
                    header "Host" "app.example", false, Reason.HostNotDeclared, Told.BadRequest
                    (fun head -> { head with Target = "/x" }), false, Reason.NoRow, Told.NotFound
                ] do
                Expect.equal (noted change) (isNamed, refusedAs reason told) (sprintf "%A" reason))
    ]

let private cancelTests =
    testList "cancelling" [
        testCase "a request cancelled from outside is answered nothing, and is no time-out" (fun () ->
            let handed = Handed()
            let token = TaskCompletionSource<CancellationToken>()
            use client = new CancellationTokenSource()

            let served =
                bound plainRow notAsked (fun _ _ -> async {
                    let! own = Async.CancellationToken
                    token.SetResult own
                    return! never
                })

            let serving =
                Async.StartAsTask(
                    Serve.request (hostOf (ManualTime()) handed) served (asked []),
                    cancellationToken = client.Token
                )

            let token = Async.AwaitTask token.Task |> within
            client.Cancel()

            until "the request ends" (fun () -> serving.IsCompleted)
            Expect.isTrue serving.IsCanceled "cancelled, with no response"

            let record = handed.NextRecord()
            Expect.equal record.Outcome ServeOutcome.Cancelled "what is noted"
            Expect.equal record.Verdict (Some ServeVerdict.Serve) "it had been admitted"
            until "the handler is told to stop" (fun () -> token.IsCancellationRequested)
            Expect.equal handed.FailureCount 0 "and nothing failed")
    ]

let private responseTests =
    testList "responses" [
        testCase "everything that is told has a response, with no body and no reason" (fun () ->
            let methods = [
                for case in FSharpType.GetUnionCases typeof<Method> -> FSharpValue.MakeUnion(case, [||]) :?> Method
            ]

            let subsets =
                List.foldBack (fun one sets -> sets @ List.map (Set.add one) sets) methods [ Set.empty ]

            let everythingTold = [
                for case in FSharpType.GetUnionCases typeof<Told> do
                    if case.GetFields().Length = 0 then
                        yield FSharpValue.MakeUnion(case, [||]) :?> Told
                    else
                        for allowed in subsets do
                            yield FSharpValue.MakeUnion(case, [| box allowed |]) :?> Told
            ]

            Expect.equal everythingTold.Length (9 + 128) "every member, and every set of methods"

            for told in everythingTold do
                let response = Response.ofTold told
                Expect.equal response.Status (ServeDifferential.statusOf told) (sprintf "%A" told)

                match response.Body with
                | ResponseBody.Whole bytes -> Expect.isTrue bytes.IsEmpty (sprintf "%A" told)
                | other -> failtestf "%A" other

                match told, response.Headers with
                | Told.MethodNotAllowed allowed, [ { Field = "Allow"; Content = content } ] ->
                    Expect.equal
                        (content.Split(", ", StringSplitOptions.RemoveEmptyEntries)
                         |> Seq.choose Method.read
                         |> Set.ofSeq)
                        allowed
                        content
                | Told.MethodNotAllowed _, other -> failtestf "%A" other
                | _, headers -> Expect.isEmpty headers (sprintf "%A" told))

        testCase "the lines that are the server's are three, in any case, and no other is" (fun () ->
            let isServersOwn name =
                Response.isServersOwn { Field = name; Content = "x" }

            for name in [ "Content-Length"; "Transfer-Encoding"; "Connection" ] do
                for written in [ name; name.ToLowerInvariant(); name.ToUpperInvariant() ] do
                    Expect.isTrue (isServersOwn written) written

                for other in [ "X-" + name; name + "s"; name.Substring 1; name.Replace('n', 'm') ] do
                    Expect.isFalse (isServersOwn other) other

            for name in [ "Content-Type"; "Content-Encoding"; "Set-Cookie"; "Date"; "Server"; ""; null ] do
                Expect.isFalse (isServersOwn name) $"%A{name}"

            Expect.isTrue (Response.isServersOwn { Field = "Connection"; Content = "" }) "whatever it holds")

        testCase "whether a response has a body, and the length a server says, for every method and status" (fun () ->
            let methods = [
                for case in FSharpType.GetUnionCases typeof<Method> ->
                    FSharpValue.MakeUnion(case, [||]) :?> Method |> Method.write
            ]

            let bytes = ResponseBody.Whole(bytesOf "whole")
            let none = ResponseBody.Whole ReadOnlyMemory.Empty
            let pushed = ResponseBody.Pushed(fun _ -> failwith "it was run")

            // Whether there is a body; and the length where the handler gave bytes, gave none, and pushes.
            let usual = true, (Some 5, Some 0, None)
            let usualToHead = false, (Some 5, None, None)

            let expected =
                function
                | "HEAD", 204 -> false, (None, None, None)
                | "HEAD", 205 -> false, (Some 0, Some 0, Some 0)
                | "HEAD", _ -> usualToHead
                | _, 204 -> false, (None, None, None)
                | _, 205 -> false, (Some 0, Some 0, Some 0)
                | _, 304 -> false, (None, None, None)
                | _ -> usual

            let mutable compared = 0

            // HTTP compares a method with regard to case, so `head` is another one.
            for method in methods @ [ "head"; "TRACE" ] do
                for status in 200..599 do
                    let length body =
                        Response.contentLength method {
                            Status = status
                            Headers = [
                                {
                                    Field = "Content-Length"
                                    Content = "1"
                                }
                            ]
                            Body = body
                        }

                    Expect.equal
                        (Response.hasBody method status, (length bytes, length none, length pushed))
                        (expected (method, status))
                        $"{method} {status}"

                    compared <- compared + 1

            Expect.equal compared (9 * 400) "the seven methods of a row and two others, with every status")

        testCase "a row of a development build refuses in serving as if nothing were there" (fun () ->
            let missing = Response.ofTold Told.NotFound

            let row = {
                plainRow with
                    Exposure = {
                        SchemaVersions = []
                        DevelopmentOnly = true
                    }
            }

            let handed = Handed()

            let refusedBy row handler =
                let response =
                    Serve.request (hostOf (ManualTime()) handed) (bound row notAsked handler) (asked [ "12345678901" ])
                    |> within

                Expect.equal (response.Status, response.Headers) (missing.Status, missing.Headers) "as a missing row"

                match handed.NextRecord().Outcome with
                | ServeOutcome.Refused refused ->
                    Expect.equal refused.Told Told.NotFound "what is told"
                    refused.Reason
                | other -> failtestf "%A" other

            Expect.equal
                [
                    refusedBy row (fun _ body -> async {
                        do! readInto (ResizeArray()) body
                        return answerOf 200 ""
                    })
                    refusedBy (withTime 0u row) (fun _ _ -> never)
                    refusedBy row (fun _ _ -> failwith "raised")
                ]
                [ Reason.BodyPastLimit; Reason.TimeLimitReached; Reason.ServingFailed ]
                "the reasons stay exact")

        testCase "a piece pushed after the client has gone is not written" (fun () ->
            let written = ResizeArray()
            let answers = ResizeArray()

            let served =
                bound plainRow notAsked (fun _ _ ->
                    async.Return {
                        answerOf 200 "" with
                            Body =
                                ResponseBody.Pushed(fun push -> async {
                                    for piece in [ "a"; "b"; "c"; "d" ] do
                                        let! isThere = push (bytesOf piece)
                                        answers.Add isThere
                                })
                    })

            let response =
                Serve.request (hostOf (ManualTime()) (Handed())) served (asked []) |> within

            match response.Body with
            | ResponseBody.Pushed push ->
                push (fun piece -> async {
                    written.Add(textOf piece)
                    // The client goes after the second piece, and a server may well say later that somebody is there.
                    return written.Count <> 2
                })
                |> within
            | other -> failtestf "%A" other

            Expect.equal (List.ofSeq written) [ "a"; "b" ] "what was written"
            Expect.equal (List.ofSeq answers) [ true; false; false; false ] "what each push answered")

        testCase "a pushed body may hold its handler's cancellation, and reads no more of the request" (fun () ->
            let mutable isCancelled = true
            let mutable read = None

            let served =
                bound plainRow notAsked (fun _ body -> async {
                    let! own = Async.CancellationToken

                    return {
                        answerOf 200 "" with
                            Body =
                                ResponseBody.Pushed(fun _ -> async {
                                    isCancelled <- own.IsCancellationRequested
                                    let! found = body.Read()
                                    read <- Some found
                                })
                    }
                })

            let response =
                Serve.request (hostOf (ManualTime()) (Handed())) served (asked [ "a" ])
                |> within

            match response.Body with
            | ResponseBody.Pushed push -> within (push (fun _ -> async.Return true))
            | other -> failtestf "%A" other

            Expect.isFalse isCancelled "the handler's cancellation was not asked for"
            Expect.equal read (Some BodyRead.Stopped) "the body is closed")
    ]

let private bindingTests =
    testList "binding" [
        testCase "only `bind` makes a surface that can be served, and serving takes nothing else" (fun () ->
            for sealedType in
                [
                    typedefof<ServedSurface<_, _, _>>
                    typedefof<RowBinding<_, _, _>>
                    typeof<RequestBody>
                ] do
                Expect.isEmpty (sealedType.GetConstructors()) sealedType.Name
                Expect.isTrue sealedType.IsSealed sealedType.Name

                Expect.isFalse
                    (FSharpType.IsRecord sealedType || FSharpType.IsUnion sealedType)
                    (sealedType.Name + " cannot be copied with a change")

            let servedType = typedefof<ServedSurface<_, _, _>>

            let methods =
                typeof<Method>.Assembly.GetExportedTypes()
                |> Array.collect (fun t -> t.GetMethods())
                |> Array.filter (fun m -> not m.IsVirtual)

            let mentions (sought: Type) (inType: Type) =
                let rec holds (t: Type) =
                    t.IsGenericType
                    && (t.GetGenericTypeDefinition() = sought
                        || Array.exists holds (t.GetGenericArguments()))

                holds inType

            Expect.equal
                [
                    for m in methods do
                        if mentions servedType m.ReturnType then
                            m.Name
                ]
                [ "bind" ]
                "what answers one"

            let request =
                methods
                |> Array.filter (fun m ->
                    m.GetParameters()
                    |> Array.exists (fun p -> p.ParameterType = typeof<ServerRequest>))

            Expect.equal [ for m in request -> m.Name ] [ "request" ] "one function takes a request to be served"

            Expect.isTrue
                (request.[0].GetParameters()
                 |> Array.exists (fun p -> mentions servedType p.ParameterType))
                "and it takes a served surface")

        testCase "no two rows of a valid surface have one kind, so a kind names its row" (fun () ->
            let rng = Random 20261230
            let mutable rows = 0

            for surface in DecisionDifferential.drawnSurfaces rng 3000 do
                let kinds = surface.Surface.Rows |> List.map _.Kind
                rows <- rows + kinds.Length
                Expect.equal (List.distinct kinds).Length kinds.Length (sprintf "%A" kinds)

            Expect.isGreaterThan rows 1000 "rows were drawn")

        testCase "bindings in any order serve each row by its own handler" (fun () ->
            let rng = Random 73

            for surface in DecisionDifferential.drawnSurfaces rng 500 do
                let handler _ _ = never

                let bindings =
                    surface.Surface.Rows
                    |> List.map (fun row ->
                        if row.Kind.IsInbound then
                            RowBinding.inbound HandlerForm.Raw row.Kind (fun _ _ -> never) handler
                        else
                            RowBinding.create HandlerForm.Raw row.Kind handler)

                match ServedSurface.bind surface (List.sortBy (fun _ -> rng.Next()) bindings) with
                | Ok served ->
                    Expect.equal
                        (served.Bindings |> List.map _.Row)
                        (surface.Surface.Rows |> List.map _.Kind)
                        "in the order of the rows"
                | Error faults -> failtestf "%A" faults

                match bindings with
                | _ :: rest ->
                    Expect.equal
                        (ServedSurface.bind surface rest |> Result.map ignore)
                        (Error [ BindingFault.NoHandler 0 ])
                        "one binding fewer"
                | [] -> ())
    ]

let tests =
    testList "Serve" [
        bindingTests
        bodyTests
        timeTests
        raisingTests
        recordTests
        cancelTests
        responseTests
    ]
