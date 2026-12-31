// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.Route.AspNetCore

open System
open System.Buffers
open System.Collections.Generic
open System.IO
open System.Threading
open System.Threading.Tasks
open Fuaran.Route
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Http.Features
open Microsoft.Extensions.Primitives

/// The request as the server received it.
module internal Incoming =

    let private isNamed (name: string) (header: HeaderField) =
        String.Equals(header.Field, name, StringComparison.OrdinalIgnoreCase)

    /// The head of a request. **The target is the server's raw target and nothing else.** The path the framework gives a
    /// handler was decoded and shortened, and a target made from it would pass what the head step refuses.
    let head (context: HttpContext) : RequestHead =
        let request = context.Features.GetRequiredFeature<IHttpRequestFeature>()

        let detection =
            context.Features.GetRequiredFeature<IHttpRequestBodyDetectionFeature>()

        let headers = [
            for KeyValue(name, contents) in request.Headers do
                for content in contents do
                    { Field = name; Content = content }
        ]

        {
            Method = request.Method
            Target = request.RawTarget
            Headers = headers
            UnannouncedBody =
                detection.CanHaveBody
                && not (
                    List.exists (isNamed "Content-Length") headers
                    || List.exists (isNamed "Transfer-Encoding") headers
                )
        }

    /// How long a body that broke off is held back, to learn whether the client has gone.
    let private untilGone = TimeSpan.FromSeconds 5.

    /// How long to wait for the server to say that the client has gone, after a read that failed. It says so a moment
    /// after the read, and by then a failure would have been taken for one of the application. A body that ends too soon
    /// raises the same exception as one whose framing is broken, so after that one the wait has an end.
    let private waitAfter (lifetime: IHttpRequestLifetimeFeature) (why: exn) : TimeSpan =
        match why with
        | _ when lifetime.RequestAborted.IsCancellationRequested -> Timeout.InfiniteTimeSpan
        | :? BadHttpRequestException as bad ->
            if bad.StatusCode = StatusCodes.Status400BadRequest then
                untilGone
            else
                TimeSpan.Zero
        | :? IOException
        | :? OperationCanceledException -> Timeout.InfiniteTimeSpan
        | _ -> TimeSpan.Zero

    /// Wait for a read. A task hands over what it raised inside another exception, which says nothing.
    let private finished (reading: Task<int>) : Async<int> = async {
        try
            return! Async.AwaitTask reading
        with :? AggregateException as many when many.InnerExceptions.Count = 1 ->
            return raise many.InnerException
    }

    /// The body of a request, read a piece at a time and never ahead.
    [<Sealed>]
    type Body(context: HttpContext, lifetime: IHttpRequestLifetimeFeature) =
        let gate = obj ()
        // It is the request's own and never goes back to a pool, so bytes that a handler still holds are not another's.
        let bytes = lazy Array.zeroCreate<byte> 16384
        let mutable reading: Task = Task.CompletedTask

        // A read is given up through the pipe. One that is cancelled by a token leaves the server's reader in the middle of a
        // read, and the server then cannot read what is left and ends the connection.
        let readOn (stop: CancellationToken) : Task<int> = task {
            let reader = context.Request.BodyReader
            use _ = stop.Register(fun () -> reader.CancelPendingRead())
            let mutable length = -1

            while length < 0 do
                let! came = reader.ReadAsync()

                if stop.IsCancellationRequested then
                    reader.AdvanceTo came.Buffer.Start
                    raise (OperationCanceledException stop)

                let piece = came.Buffer.Slice(0L, min came.Buffer.Length (int64 bytes.Value.Length))
                piece.CopyTo(bytes.Value.AsSpan())
                reader.AdvanceTo piece.End

                if not piece.IsEmpty || came.IsCompleted then
                    length <- int piece.Length

            return length
        }

        let read (stop: CancellationToken) : Task<int> =
            lock gate (fun () ->
                if stop.IsCancellationRequested then
                    Task.FromCanceled<int> stop
                else
                    let next = readOn stop
                    reading <- next
                    next)

        member _.ReadPiece() : Async<ReadOnlyMemory<byte> option> = async {
            let! stop = Async.CancellationToken

            try
                let! length = read stop |> finished

                return
                    if length = 0 then
                        None
                    else
                        Some(ReadOnlyMemory(bytes.Value, 0, length))
            with why ->
                do! Task.Delay(waitAfter lifetime why, stop) |> Async.AwaitTask
                return raise why
        }

        /// Wait for a read that was given up. The server reads what is left of the body once the request is done with,
        /// and two may not read at once.
        member _.Settled() : Task = task {
            let last = lock gate (fun () -> reading)
            do! last.ContinueWith((fun (ended: Task) -> ignore ended.Exception), TaskScheduler.Default)
        }

/// A pushed response while it is open.
[<Sealed>]
type internal PushedStream(lifetime: IHttpRequestLifetimeFeature) =
    let gate = obj ()
    let mutable isClosed = false
    let mutable hasEnded = false

    member _.IsGone = isClosed || lifetime.RequestAborted.IsCancellationRequested

    /// End the connection, or the stream where the protocol has several on one. So a client never takes a body that was
    /// cut off for a whole one, and a flush that waits for the client ends. After the end of the response this does
    /// nothing, since the server may have another request on the same connection.
    member _.Close() =
        lock gate (fun () ->
            if not hasEnded then
                isClosed <- true
                lifetime.Abort())

    member _.End() = lock gate (fun () -> hasEnded <- true)

module internal Outgoing =

    /// The lines that say how a message is framed or what becomes of its connection. They are the server's to write.
    let private isServers (header: HeaderField) =
        [ "Content-Length"; "Transfer-Encoding"; "Connection" ]
        |> List.exists (fun name -> String.Equals(name, header.Field, StringComparison.OrdinalIgnoreCase))

    /// Set the status and the header lines, and answer what takes them back. It raises where the server refuses a line.
    let start (response: HttpResponse) (answer: Response) : unit -> unit =
        let lines = answer.Headers |> List.filter (isServers >> not)
        let status = response.StatusCode

        let before = [ for line in lines -> KeyValuePair(line.Field, response.Headers.[line.Field]) ]

        let undo () =
            response.StatusCode <- status

            for KeyValue(name, contents) in before do
                response.Headers.[name] <- contents

        try
            response.StatusCode <- answer.Status

            for line in lines do
                response.Headers.Append(line.Field, StringValues line.Content)

            undo
        with _ ->
            undo ()
            reraise ()

    /// Whether a response to this method, with this status, has a body.
    let hasBody (method: string) (status: int) =
        method <> "HEAD" && status <> 204 && status <> 205 && status <> 304

    /// Write a body that is all there, once and with its length. A response to `HEAD` says the length and writes nothing.
    let whole (response: HttpResponse) (method: string) (bytes: ReadOnlyMemory<byte>) : Task = task {
        if hasBody method response.StatusCode then
            response.ContentLength <- int64 bytes.Length

            if not bytes.IsEmpty then
                let! _ = response.BodyWriter.WriteAsync bytes
                ()
        elif method = "HEAD" && not bytes.IsEmpty then
            response.ContentLength <- int64 bytes.Length
    }

    /// Write the status and the headers, and then what the function pushes, each piece flushed before its push answers.
    /// Where a push answers false, the connection has been ended. Where the status and the headers cannot be sent, because
    /// the stream was closed or the client is gone, the function is not run.
    let pushed
        (context: HttpContext)
        (stream: PushedStream)
        (push: (ReadOnlyMemory<byte> -> Async<bool>) -> Async<unit>)
        : Task =
        let writer = context.Response.BodyWriter

        let send (piece: ReadOnlyMemory<byte>) : Async<bool> = async {
            if stream.IsGone then
                return false
            else
                try
                    // Over HTTP/2 the server answers a write of no bytes as if the client had gone.
                    let flushing =
                        if piece.IsEmpty then
                            writer.FlushAsync()
                        else
                            writer.WriteAsync piece

                    let! flushed = flushing.AsTask() |> Async.AwaitTask

                    if flushed.IsCompleted || flushed.IsCanceled then
                        stream.Close()

                    return not stream.IsGone
                with _ ->
                    stream.Close()
                    return false
        }

        task {
            let! isBegun = send ReadOnlyMemory.Empty |> Async.StartAsTask

            if isBegun then
                do! push send |> Async.StartAsTask
        }
