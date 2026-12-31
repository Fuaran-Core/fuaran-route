// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.Route

open System
open System.Buffers
open System.Threading
open System.Threading.Tasks

/// Which verdict the decision answered.
[<RequireQualifiedAccess>]
type ServeVerdict =
    | Serve
    | NeedsApproval
    | Refused

/// What became of a request.
[<RequireQualifiedAccess>]
type ServeOutcome =
    /// The response is the one the handler answered or, where approval is needed, `AskApproval`.
    | Answered
    /// The request was refused, by the decision or while it was served.
    | Refused of Refused
    /// Whoever asked for the request to be served cancelled it, as a server does when the client goes away. Nothing
    /// was answered.
    | Cancelled

/// What is noted of one request. It holds no text of the request: not the target, a captured value, a header, a
/// principal or a scope.
type ServeRecord<'requirement> = {
    /// The row that matched, where one did. A row that only a development build has is not one in another build.
    Row: Row<'requirement> option
    /// What the decision answered. None where the request ended before it did.
    Verdict: ServeVerdict option
    Outcome: ServeOutcome
    /// From when the request was given to be served to when its answer was settled. The writing of the answer comes
    /// after, the pushing of a body included.
    Elapsed: TimeSpan
}

/// What an application supplies to have requests served.
type ServeHost<'principal, 'scope, 'requirement> = {
    Rules: HeadRules
    Stages: Stages<'principal, 'scope, 'requirement>
    /// Put up for approval a request that needs it, and answer what its client is told. No handler runs.
    AskApproval: Approval<'principal, 'scope, 'requirement> -> Async<Response>
    /// Handed one record for each request. It is not waited for, so one that is slow, raises or never answers changes
    /// no answer. One that never answers keeps what it holds, for each request.
    Record: ServeRecord<'requirement> -> Async<unit>
    /// Handed what a stage, `AskApproval`, a verifier or a handler raised, where that is why the request was refused.
    /// It can hold text of the request, so it is in no record and in no response. It is not waited for either.
    Failed: exn -> Async<unit>
    /// The clock and the timer: `TimeProvider.System`, except where a test tells the time.
    Time: TimeProvider
}

/// Serve requests: decide each, and run the handler of the row that was admitted under the limits of the row.
[<RequireQualifiedAccess>]
module Serve =

    /// How the serving of a request came to an end.
    [<RequireQualifiedAccess>]
    type private End =
        | Answer of Response
        | Refuse of Refused
        | Fail of exn
        | Cancel

    /// Do something the answer does not wait for and cannot be changed by.
    let private aside (work: unit -> Async<unit>) : unit =
        Async.Start(
            async {
                try
                    do! work ()
                with _ ->
                    ()
            },
            CancellationToken.None
        )

    /// Ask for a cancellation. What is registered on it may be a handler's, so it is not waited for, and what it raises
    /// is looked at and dropped.
    let private cancel (source: CancellationTokenSource) : unit =
        source.CancelAsync().ContinueWith((fun (cancelled: Task) -> ignore cancelled.Exception), TaskScheduler.Default)
        |> ignore

    /// Every byte of a body. What it takes up grows with what came, and not with the limit or with an announced length.
    let private readWhole (body: RequestBody) : Async<ReadOnlyMemory<byte>> =
        let whole = ArrayBufferWriter<byte>()

        let rec next () = async {
            match! body.Read() with
            | BodyRead.Piece piece ->
                whole.Write piece.Span
                return! next ()
            | BodyRead.End -> return whole.WrittenMemory
            | BodyRead.Stopped ->
                // The request has been answered, so what this ends with goes nowhere.
                return raise (OperationCanceledException())
        }

        next ()

    /// A source of one piece and then the end.
    let private pieceOf (bytes: ReadOnlyMemory<byte>) : unit -> Async<ReadOnlyMemory<byte> option> =
        let mutable rest = Some bytes

        fun () -> async {
            let piece = rest
            rest <- None
            return piece
        }

    /// Decide a matched request and, on a verdict to serve and on no other, run the handler bound to its row.
    let private decideAndRun
        (host: ServeHost<'principal, 'scope, 'requirement>)
        (served: ServedSurface<'principal, 'scope, 'requirement>)
        (matched: MatchedRequest<'requirement>)
        (bodyOf: (unit -> Async<ReadOnlyMemory<byte> option>) -> RequestBody)
        (request: ServerRequest)
        (decided: ServeVerdict -> unit)
        : Async<End> =
        async {
            match! Decision.admit host.Stages matched with
            | Verdict.Refused refused ->
                decided ServeVerdict.Refused
                return End.Refuse refused
            | Verdict.NeedsApproval approval ->
                decided ServeVerdict.NeedsApproval
                let! response = host.AskApproval approval
                return End.Answer(Response.given response)
            | Verdict.Serve admission ->
                decided ServeVerdict.Serve
                let binding = served.BindingOf matched.Row

                let run body = async {
                    let! response = binding.Handler admission body
                    return End.Answer(Response.given response)
                }

                match binding.Verifier with
                | None -> return! run (bodyOf request.ReadPiece)
                | Some verify ->
                    let! bytes = readWhole (bodyOf request.ReadPiece)
                    let! isVerified = verify admission bytes

                    if isVerified then
                        return! run (bodyOf (pieceOf bytes))
                    else
                        return End.Refuse(Refused.by matched.Row Reason.NotVerified)
        }

    /// The longest a timer waits. A row's limit can be one millisecond more.
    let private longestWait = 4294967294u

    /// Serve a matched request to its end: whichever comes first of an answer, a failure, a body past the limit, the
    /// row's time and a cancellation from outside. Exactly one of them is the end, and what comes later is dropped.
    let private toItsEnd
        (host: ServeHost<'principal, 'scope, 'requirement>)
        (served: ServedSurface<'principal, 'scope, 'requirement>)
        (matched: MatchedRequest<'requirement>)
        (request: ServerRequest)
        (decided: ServeVerdict -> unit)
        (outside: CancellationToken)
        : Task<End> =
        backgroundTask {
            let limits = matched.Row.Limits

            let refuse reason =
                End.Refuse(Refused.by matched.Row reason)

            if limits.TimeMilliseconds = 0u then
                // The time is over as it begins, so nothing is asked.
                return refuse Reason.TimeLimitReached
            else
                let ended =
                    TaskCompletionSource<End> TaskCreationOptions.RunContinuationsAsynchronously

                let endWith (how: End) = ended.TrySetResult how |> ignore

                // Reading ends with every request, and what runs is ended only where it did not answer: a pushed body
                // is run after the answer, and may hold the handler's cancellation.
                let running = new CancellationTokenSource()
                let reading = new CancellationTokenSource()

                let bodyOf readPiece =
                    RequestBody(
                        limits.BodyBytes,
                        readPiece,
                        (fun () -> ended.Task.IsCompleted),
                        (fun () -> endWith (refuse Reason.BodyPastLimit)),
                        reading.Token
                    )

                use _ = outside.Register(fun () -> endWith End.Cancel)

                use _ =
                    host.Time.CreateTimer(
                        (fun _ -> endWith (refuse Reason.TimeLimitReached)),
                        null,
                        TimeSpan.FromMilliseconds(float (min limits.TimeMilliseconds longestWait)),
                        Timeout.InfiniteTimeSpan
                    )

                // On a thread of its own, so that a handler that never gives its thread back holds no answer.
                Async
                    .StartAsTask(
                        decideAndRun host served matched bodyOf request decided,
                        cancellationToken = running.Token
                    )
                    .ContinueWith(
                        (fun (finished: Task<End>) ->
                            if finished.IsCompletedSuccessfully then
                                endWith finished.Result
                            elif finished.IsFaulted then
                                endWith (End.Fail finished.Exception.InnerException)
                            else
                                endWith (End.Fail(OperationCanceledException()))),
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default
                    )
                |> ignore

                let! how = ended.Task
                cancel reading

                match how with
                | End.Answer _ -> ()
                | End.Refuse _
                | End.Fail _
                | End.Cancel -> cancel running

                return how
        }

    /// The one answer to a request, or none where it was cancelled from outside.
    let private toResponse
        (host: ServeHost<'principal, 'scope, 'requirement>)
        (served: ServedSurface<'principal, 'scope, 'requirement>)
        (request: ServerRequest)
        (outside: CancellationToken)
        : Task<Response option> =
        backgroundTask {
            let began = host.Time.GetTimestamp()
            let mutable row = None
            // Set by the thread that decides, and read here once the request has ended.
            let verdict = ref None

            let! how =
                match Head.step host.Rules served.Surface request.Head with
                | Error(refusing, refused) ->
                    row <- refusing
                    verdict.Value <- Some ServeVerdict.Refused
                    Task.FromResult(End.Refuse refused)
                | Ok matched ->
                    row <- Some matched.Row
                    toItsEnd host served matched request (fun answered -> verdict.Value <- Some answered) outside

            let outcome =
                match how with
                | End.Answer _ -> ServeOutcome.Answered
                | End.Cancel -> ServeOutcome.Cancelled
                | End.Refuse refused -> ServeOutcome.Refused refused
                | End.Fail why ->
                    aside (fun () -> host.Failed why)
                    ServeOutcome.Refused(Refused.by row.Value Reason.ServingFailed)

            let record = {
                Row = row
                Verdict = verdict.Value
                Outcome = outcome
                Elapsed = host.Time.GetElapsedTime began
            }

            aside (fun () -> host.Record record)

            return
                match how, outcome with
                | End.Answer response, _ -> Some response
                | _, ServeOutcome.Refused refused -> Some(Response.ofTold refused.Told)
                | _ -> None
        }

    /// Serve a request: decide it and, on a verdict to serve and on no other, run the handler of its row, or else
    /// answer the refusal. It answers one response, which a server writes as it is.
    ///
    /// The row's time covers everything from the match of the row to the answer: the stages, the reading of the body, a
    /// verifier and the handler. When it is over the request is refused at once, and what still runs is asked to stop.
    /// Code that never looks at its cancellation runs on, and what it answers or raises is dropped.
    let request
        (host: ServeHost<'principal, 'scope, 'requirement>)
        (served: ServedSurface<'principal, 'scope, 'requirement>)
        (request: ServerRequest)
        : Async<Response> =
        async {
            let! outside = Async.CancellationToken

            match! toResponse host served request outside |> Async.AwaitTask with
            | Some response -> return response
            | None ->
                return! Async.FromContinuations(fun (_, _, cancelled) -> cancelled (OperationCanceledException outside))
        }
