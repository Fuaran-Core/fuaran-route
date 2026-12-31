// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The loopback as what serves a request, for the runner of the corpus, and what the tests of it share.
module Fuaran.Route.Testing.Tests.InProcess

open System
open System.Threading
open System.Threading.Tasks
open Expecto
open Fuaran.Route
open Fuaran.Route.Testing
open Fuaran.Route.Tests
open Fuaran.Route.AspNetCore.Tests.Hosting
open Fuaran.Transport

/// Run to an answer, or fail the test. The time only fails a run that would never end. It is waited for outside the
/// computation, since one that waits for something that never comes does not end when it is cancelled.
let within (work: Async<'value>) : 'value =
    let running = Async.StartAsTask work

    if Task.WaitAny([| running :> Task |], 120000) < 0 then
        failtest "it did not end"

    running.GetAwaiter().GetResult()

let sameName (name: string) (header: HeaderField) = Headers.sameName name header.Field

/// Every byte of a request's body, or none where it has no piece.
let private wholeBody (request: ServerRequest) : byte[] option =
    let rec next (read: byte[] list) =
        match within (request.ReadPiece()) with
        | Some piece -> next (piece.ToArray() :: read)
        | None -> read

    match next [] with
    | [] -> None
    | read -> Some(Array.concat (List.rev read))

/// A response of the loopback as the library answered it: without the length, which a server adds.
let private answered (response: HttpByteResponse) : Response = {
    Status = response.StatusCode
    Headers = [
        for name, content in response.Headers do
            if not (Headers.sameName "Content-Length" name) then
                { Field = name; Content = content }
    ]
    Body = ResponseBody.Whole(ReadOnlyMemory response.Body)
}

let private asRequest (head: RequestHead) (url: string) (body: byte[] option) : HttpByteRequest = {
    HttpByteRequest.Method = head.Method
    Url = url
    Headers = [ for header in head.Headers -> header.Field, header.Content ]
    Body = body
}

/// Send a request as a client writes it: its body whole, and announced by the loopback.
let asClient: Served.Library<'principal, 'scope, 'requirement> =
    fun host served request -> async {
        let transport = Loopback.transport { Host = None; AsSent = id } host served
        let! response = transport.SendBytes(asRequest request.Head request.Head.Target (wholeBody request))
        return answered response
    }

/// Send exactly the request of a vector, at the address that `urlOf` makes of its head. What a client's request cannot
/// say, and nothing else, is changed as it is sent: the pieces of the body, that no line announces it or that one says a
/// wrong length, a target that is itself an address or has a `#` in it, and the blanks at the ends of a content.
let exactly (urlOf: RequestHead -> string) : Served.Library<'principal, 'scope, 'requirement> =
    fun host served request -> async {
        let head = request.Head

        let isTargetUnsaid =
            not (isNull head.Target)
            && (head.Target.StartsWith "http" || head.Target.Contains '#')

        let areLinesUnsaid =
            head.Headers
            |> List.exists (fun header ->
                sameName "Content-Length" header
                || (not (isNull header.Content)
                    && header.Content.Trim([| ' '; '\t' |]) <> header.Content))

        let asSent (sent: ServerRequest) = {
            Head = {
                sent.Head with
                    Target = if isTargetUnsaid then head.Target else sent.Head.Target
                    Headers = if areLinesUnsaid then head.Headers else sent.Head.Headers
                    UnannouncedBody = head.UnannouncedBody
            }
            ReadPiece = request.ReadPiece
        }

        let sent = {
            asRequest head (urlOf head) None with
                HttpByteRequest.Headers = [
                    for header in head.Headers do
                        if not (sameName "Content-Length" header) then
                            header.Field, header.Content
                ]
        }

        let! response = (Loopback.transport { Host = None; AsSent = asSent } host served).SendBytes sent
        return answered response
    }

(* ---- a table, and calls to it ---- *)

/// The host of the adapter's tests on a clock that stands still, so that no row's time runs out.
let hostFor (handed: Handed) : ServeHost<string, string, string> = {
    hostOf handed with
        Time = ManualTime()
}

/// A transport over these routes.
let transportOver (handed: Handed) (routes: Route list) : IHttpTransport =
    Loopback.transport (Loopback.toHost "app.example") (hostFor handed) (tableOf routes)

/// A response that pushes its body.
let pushing (status: int) (push: (ReadOnlyMemory<byte> -> Async<bool>) -> Async<unit>) : Response = {
    Status = status
    Headers = []
    Body = ResponseBody.Pushed push
}

/// A function that pushes these pieces, one after another.
let pieces (all: byte[] list) (send: ReadOnlyMemory<byte> -> Async<bool>) : Async<unit> = async {
    for piece in all do
        let! _ = send (ReadOnlyMemory piece)
        ()
}

let utf8 (text: string) : byte[] = Text.Encoding.UTF8.GetBytes text

let getBytes (url: string) : HttpByteRequest =
    HttpByteRequest.ofText (HttpRequest.get url [])

/// Every piece that is left of a stream.
let rest (stream: HttpByteStream) : Async<byte[] list> =
    let rec next read = async {
        match! stream.Next() with
        | Some piece -> return! next (piece :: read)
        | None -> return List.rev read
    }

    next []

/// The four members of a transport, by name, each as a call that is only made.
let members: (string * (IHttpTransport -> string -> Async<unit>)) list = [
    "Send", (fun transport url -> transport.Send(HttpRequest.get url []) |> Async.Ignore)
    "Stream", (fun transport url -> transport.Stream(HttpRequest.get url [], ignore) |> Async.Ignore)
    "SendBytes", (fun transport url -> transport.SendBytes(getBytes url) |> Async.Ignore)
    "StreamBytes", (fun transport url -> transport.StreamBytes(getBytes url) |> Async.Ignore)
]

/// What a computation raised.
let raised (what: string) (work: Async<'value>) : exn =
    match within (Async.Catch work) with
    | Choice2Of2 why -> why
    | Choice1Of2 value -> failtestf "%s: it answered %A" what value

/// Wait for a task to be cancelled. One that ends otherwise fails the test.
let isCancelled (what: string) (work: Task<'value>) : unit =
    within (
        work.ContinueWith((fun (ended: Task<'value>) -> ended.Status), TaskScheduler.Default)
        |> Async.AwaitTask
    )
    |> fun status -> Expect.equal status TaskStatus.Canceled what

/// Something that happens once, and can be waited for.
[<Sealed>]
type Signal() =
    let source = TaskCompletionSource TaskCreationOptions.RunContinuationsAsynchronously

    member _.Set() = source.TrySetResult() |> ignore
    member _.Wait() : Async<unit> = source.Task |> Async.AwaitTask

/// Start a computation on this thread, and answer it where it first waits.
let started (cancellation: CancellationToken) (work: Async<'value>) : Task<'value> =
    Async.StartImmediateAsTask(work, cancellationToken = cancellation)
