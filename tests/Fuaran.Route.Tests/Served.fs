// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Serving as values that compare: a request with its body in pieces, what its handler does, and what was then answered,
/// read and noted. Time is told by hand, so no test waits for a clock.
module Fuaran.Route.Tests.Served

open System
open System.Text
open System.Threading.Tasks
open Expecto
open Fuaran.Route

(* ---- time ---- *)

type ManualTime = Fuaran.Route.Testing.ManualTime

(* ---- a request and what is done with it ---- *)

/// Something that never comes, and does not look at a cancellation.
let never<'value> : Async<'value> = async { return! TaskCompletionSource<'value>().Task |> Async.AwaitTask }

/// Run to an answer, or fail the test where none has come after so many milliseconds. It is waited for outside the
/// computation, since one that waits for something that never comes does not end when it is cancelled. The work begins on
/// this thread: were it to need another, callers that hold every thread of the pool would all wait for one.
let endsWithin (milliseconds: int) (work: Async<'value>) : 'value =
    let running = Async.StartImmediateAsTask work

    if Task.WaitAny([| running :> Task |], milliseconds) < 0 then
        failtest "it did not end"

    running.GetAwaiter().GetResult()

/// Run to an answer. The time only fails a run that would never end, and decides nothing.
let within (work: Async<'value>) : 'value = endsWithin 120000 work

let bytesOf (text: string) : ReadOnlyMemory<byte> =
    ReadOnlyMemory(Encoding.UTF8.GetBytes text)

let textOf (bytes: ReadOnlyMemory<byte>) : string = Encoding.UTF8.GetString bytes.Span

/// A server that has these pieces, and then the end each time it is asked.
let piecesOf (pieces: string list) : unit -> Async<ReadOnlyMemory<byte> option> =
    let mutable rest = pieces

    fun () -> async {
        match rest with
        | [] -> return None
        | piece :: later ->
            rest <- later
            return Some(bytesOf piece)
    }

let answerOf (status: int) (text: string) : Response = {
    Status = status
    Headers = []
    Body = ResponseBody.Whole(bytesOf text)
}

/// Read a body to its end, or until nothing more is handed on, noting each piece.
let readInto (read: ResizeArray<string>) (body: RequestBody) : Async<unit> =
    let rec next () = async {
        match! body.Read() with
        | BodyRead.Piece piece ->
            read.Add(textOf piece)
            return! next ()
        | BodyRead.End
        | BodyRead.Stopped -> return ()
    }

    next ()

/// What a handler does. One that answers, answers 200 with the text it read, and it does so where its reading was
/// stopped too.
[<RequireQualifiedAccess>]
type Handling =
    | Reads
    | IgnoresTheBody
    | Raises
    /// The row's time passes while it runs, and it never answers.
    | RunsOutOfTime

/// A request to serve, and everything that decides what is answered.
type Case<'principal, 'scope, 'requirement> = {
    Surface: ValidatedSurface<'requirement>
    Rules: HeadRules
    Stages: Stages<'principal, 'scope, 'requirement>
    Request: RequestHead
    Pieces: string list
    /// What the verifier of an inbound row answers; none where it must not be asked.
    Verified: bool option
    Handling: Handling
}

/// A handler that ran: of which row, for whom, and what it read.
type Ran<'principal, 'scope> = {
    Row: int
    Caller: Caller<'principal, 'scope>
    Read: string list
}

type Noted = {
    Row: int option
    Verdict: ServeVerdict option
    Outcome: ServeOutcome
}

type Found<'principal, 'scope> = {
    Ran: Ran<'principal, 'scope> option
    Status: int
    Headers: HeaderField list
    Body: string
    Noted: Noted
}

/// What the approval function answers here.
let askedForApproval: Response = answerOf 202 "asked"

/// Bind each row, an inbound one with this verifier, to the handler that `handler` gives for its position.
let bindAll
    (surface: ValidatedSurface<'requirement>)
    (verifier: BodyVerifier<'principal, 'scope, 'requirement>)
    (handler: int -> RowHandler<'principal, 'scope, 'requirement>)
    : ServedSurface<'principal, 'scope, 'requirement> =
    surface.Surface.Rows
    |> List.mapi (fun i row ->
        if row.Kind.IsInbound then
            RowBinding.inbound HandlerForm.Raw row.Kind verifier (handler i)
        else
            RowBinding.create HandlerForm.Typed row.Kind (handler i))
    |> ServedSurface.bind surface
    |> function
        | Ok served -> served
        | Error faults -> failtestf "the bindings do not fit: %A" faults

/// What of the library serves. It is a value, so that a copy with a mistake in it can stand in its place.
type Library<'principal, 'scope, 'requirement> =
    ServeHost<'principal, 'scope, 'requirement>
        -> ServedSurface<'principal, 'scope, 'requirement>
        -> ServerRequest
        -> Async<Response>

/// Serve a case, and say what was found.
let serve (library: Library<'principal, 'scope, 'requirement>) (case: Case<'principal, 'scope, 'requirement>) =
    let time = ManualTime()
    let noted = TaskCompletionSource<ServeRecord<'requirement>>()
    let read = ResizeArray()
    let mutable ran = None

    let verifier _ _ = async {
        match case.Verified with
        | Some answer -> return answer
        | None -> return failwith "the verifier was asked"
    }

    let handler row (admission: Admission<'principal, 'scope, 'requirement>) body = async {
        ran <- Some(row, admission.Caller)

        match case.Handling with
        | Handling.Reads -> do! readInto read body
        | Handling.IgnoresTheBody -> ()
        | Handling.Raises -> failwith "the handler raised"
        | Handling.RunsOutOfTime ->
            time.Advance(TimeSpan.FromMilliseconds(float admission.Matched.Row.Limits.TimeMilliseconds))
            return! never

        return answerOf 200 (String.concat "" read)
    }

    let response =
        library
            {
                Rules = case.Rules
                Stages = case.Stages
                AskApproval = fun _ -> async.Return askedForApproval
                Record = fun record -> async { noted.TrySetResult record |> ignore }
                Failed = fun _ -> async.Return()
                Time = time
            }
            (bindAll case.Surface verifier handler)
            {
                Head = case.Request
                ReadPiece = piecesOf case.Pieces
            }
        |> within

    let record = Async.AwaitTask noted.Task |> within

    {
        Ran =
            ran
            |> Option.map (fun (row, caller) -> {
                Row = row
                Caller = caller
                Read = List.ofSeq read
            })
        Status = response.Status
        Headers = response.Headers
        Body =
            match response.Body with
            | ResponseBody.Whole bytes -> textOf bytes
            | ResponseBody.Pushed _ -> failtest "no handler here pushes"
        Noted = {
            Row = record.Row |> Option.map (Observed.position case.Surface)
            Verdict = record.Verdict
            Outcome = record.Outcome
        }
    }
