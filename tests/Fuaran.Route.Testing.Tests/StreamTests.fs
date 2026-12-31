// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Test family `Loopback.Streams`: a pushed body and its reader. What waits is seen from a computation that was run to
/// where it waits, and never from how long something took.
module Fuaran.Route.Testing.Tests.StreamTests

open System
open System.Collections.Concurrent
open System.Threading
open System.Threading.Tasks
open Expecto
open Fuaran.Route
open Fuaran.Route.Tests
open Fuaran.Route.AspNetCore.Tests.Hosting
open Fuaran.Route.Testing.Tests.InProcess
open Fuaran.Transport

/// The functions that send a piece, one for each response that was begun. The function that pushes waits to be told to
/// end, so a test can push from its own thread.
[<Sealed>]
type private Pushing() =
    let senders = new BlockingCollection<ReadOnlyMemory<byte> -> Async<bool>>()
    let isOver = Signal()

    member _.Response =
        pushing 200 (fun send -> async {
            senders.Add send
            return! isOver.Wait()
        })

    member _.Sender = next "sender" senders
    member _.End() = isOver.Set()

let private open' (handed: Handed) (response: Response) : HttpByteStream =
    (transportOver handed [ answering "/a" response ]).StreamBytes(getBytes "/a")
    |> Served.within

/// Push a piece from this thread, and answer the push where it first waits.
let private push (send: ReadOnlyMemory<byte> -> Async<bool>) (text: string) : Task<bool> =
    started CancellationToken.None (send (Served.bytesOf text))

let private resultOf (work: Task<'value>) : 'value = Served.within (Async.AwaitTask work)

let tests =
    testList "Loopback.Streams" [
        testCase "a push is held while one piece waits for a reader that has stopped" (fun () ->
            let pushing = Pushing()
            let stream = open' (Handed()) pushing.Response
            let send = pushing.Sender
            let first = push send "one"
            Expect.isTrue (first.IsCompleted && first.Result) "there is room for one piece"

            let second = push send "two"
            Expect.isFalse second.IsCompleted "the next is held"
            Expect.equal (Served.within (stream.Next())) (Some(utf8 "one")) "the reader takes the first"
            Expect.isTrue (resultOf second) "and the second goes on"

            let third = push send "three"
            Expect.isFalse third.IsCompleted "the one after it is held in its turn"
            pushing.End()
            Expect.equal (Served.within (stream.Next())) (Some(utf8 "two")) "in order"
            Expect.equal (Served.within (stream.Next())) (Some(utf8 "three")) "to the last"
            Expect.isTrue (resultOf third) "which was taken"
            Expect.equal (Served.within (stream.Next())) None "and then the end")

        testCase "a stream is answered before anything is pushed, and each piece as it is pushed" (fun () ->
            let pushing = Pushing()
            let stream = open' (Handed()) pushing.Response
            let send = pushing.Sender

            for text in [ "one"; "two"; "three" ] do
                let reading = started CancellationToken.None (stream.Next())
                Expect.isFalse reading.IsCompleted "there is nothing to read yet"
                Expect.isTrue (resultOf (push send "")) "an empty piece says that the reader is there"
                Expect.isFalse reading.IsCompleted "and is nothing to read"
                Expect.isTrue (resultOf (push send text)) "the piece is pushed"
                Expect.equal (resultOf reading) (Some(utf8 text)) "and is read while the function still runs"

            let reading = started CancellationToken.None (stream.Next())
            Expect.isFalse reading.IsCompleted "the body has not ended while the function runs"
            pushing.End()
            Expect.equal (resultOf reading) None "it ends with the function")

        testCase "the callback has each piece of text while the function still runs" (fun () ->
            let pushing = Pushing()
            let chunks = new BlockingCollection<string>()

            let calling =
                (transportOver (Handed()) [ answering "/a" pushing.Response ])
                    .Stream(HttpRequest.get "/a" [], chunks.Add)
                |> Async.StartAsTask

            let send = pushing.Sender

            for text in [ "one"; "two" ] do
                Expect.isTrue (resultOf (push send text)) "the piece is pushed"
                Expect.equal (next "chunk" chunks) text "and handed on"

            Expect.isFalse calling.IsCompleted "the call is answered at the end"
            pushing.End()
            Expect.equal (resultOf calling).Body "" "with nothing more")

        testCase "a reader that abandons the stream has left, for a push that waits and for each later one" (fun () ->
            let handed = Handed()
            let pushing = Pushing()
            let stream = open' handed pushing.Response
            let send = pushing.Sender
            Expect.isTrue (resultOf (push send "one")) "the first waits to be read"
            let held = push send "two"
            Expect.isFalse held.IsCompleted "and the second is held"
            stream.Abandon()
            Expect.isFalse (resultOf held) "the push that waited is told that the client has gone"
            Expect.isFalse (resultOf (push send "three")) "and so is the next"
            Expect.isFalse (resultOf (push send "")) "and an empty one"
            Expect.equal (Served.within (stream.Next())) None "the reader is given nothing more"
            pushing.End()
            Expect.equal handed.Failures.Count 0 "a client that leaves is no failure")

        testCase "a push after the reader left is told so at once, where none waited" (fun () ->
            let pushing = Pushing()
            let stream = open' (Handed()) pushing.Response
            let send = pushing.Sender
            stream.Abandon()
            Expect.isFalse (resultOf (push send "one")) "the first push"
            pushing.End())

        testCase "a read that is cancelled while it waits is a reader that left" (fun () ->
            let pushing = Pushing()
            let stream = open' (Handed()) pushing.Response
            let send = pushing.Sender
            use cancellation = new CancellationTokenSource()
            let reading = started cancellation.Token (stream.Next())
            Expect.isFalse reading.IsCompleted "it waits"
            cancellation.Cancel()
            isCancelled "the read" reading
            Expect.isFalse (resultOf (push send "one")) "the push is told"
            Expect.equal (Served.within (stream.Next())) None "and there is nothing more to read"
            pushing.End())

        testCase "a call that reads a body with no end is not answered, and leaves when it is cancelled" (fun () ->
            for name, call in members |> List.filter (fst >> (<>) "StreamBytes") do
                let isLong = Signal()
                let hasLeft = Signal()

                let endless (send: ReadOnlyMemory<byte> -> Async<bool>) =
                    let rec next (count: int) = async {
                        match! send (Served.bytesOf "more") with
                        | true ->
                            if count = 100 then
                                isLong.Set()

                            return! next (count + 1)
                        | false -> hasLeft.Set()
                    }

                    next 1

                use cancellation = new CancellationTokenSource()

                let calling =
                    Async.StartAsTask(
                        call (transportOver (Handed()) [ answering "/a" (pushing 200 endless) ]) "/a",
                        cancellationToken = cancellation.Token
                    )

                Served.within (isLong.Wait())
                Expect.isFalse calling.IsCompleted $"{name} has no answer after 100 pieces"
                cancellation.Cancel()
                isCancelled name calling
                Served.within (hasLeft.Wait()))

        testCase "a callback that raises or cancels is a client that left" (fun () ->
            use cancellation = new CancellationTokenSource()

            for how, onChunk in
                [
                    "it raises", (fun (_: string) -> failwith "enough")
                    "it cancels", (fun _ -> cancellation.Cancel())
                ] do
                let pushing = Pushing()

                let calling =
                    Async.StartAsTask(
                        (transportOver (Handed()) [ answering "/a" pushing.Response ])
                            .Stream(HttpRequest.get "/a" [], onChunk),
                        cancellationToken = cancellation.Token
                    )

                let send = pushing.Sender
                Expect.isTrue (resultOf (push send "one")) "the first piece is taken"

                calling.ContinueWith(
                    (fun (ended: Task<HttpResponse>) -> ended.IsCompletedSuccessfully),
                    TaskScheduler.Default
                )
                |> resultOf
                |> fun isAnswered -> Expect.isFalse isAnswered $"{how}: the call has no answer"

                Expect.isFalse (resultOf (push send "two")) $"{how}: the function is told"
                pushing.End())
    ]
