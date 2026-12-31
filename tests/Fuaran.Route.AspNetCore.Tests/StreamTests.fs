// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Test family `Adapter.Streams`: pushed responses that wait for their client, that end early, and that are closed by
/// their key.
module Fuaran.Route.AspNetCore.Tests.StreamTests

open System
open System.Collections.Concurrent
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Threading
open System.Threading.Tasks
open Expecto
open Fuaran.Route
open Fuaran.Route.AspNetCore
open Fuaran.Route.Tests
open Fuaran.Route.AspNetCore.Tests.Hosting
open Fuaran.Route.AspNetCore.Tests.Wire
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Server.Kestrel.Core

let private pushed (push: (ReadOnlyMemory<byte> -> Async<bool>) -> Async<unit>) : Response = {
    Status = 200
    Headers = []
    Body = ResponseBody.Pushed push
}

/// Push a piece again and again until a push answers false or this many have not, handing over how many answered true.
let private pushing (piece: ReadOnlyMemory<byte>) (most: int) (first: SemaphoreSlim) (ended: BlockingCollection<int>) =
    pushed (fun send ->
        let rec next (count: int) = async {
            if count = most then
                ended.Add count
            else
                let! isThere = send piece

                if count = 0 then
                    first.Release() |> ignore

                if isThere then
                    return! next (count + 1)
                else
                    ended.Add count
        }

        next 0)

let private forEver = Int32.MaxValue

/// More than the buffers between a server and a client hold, when enough of them are sent.
let private large = ReadOnlyMemory(Array.zeroCreate<byte> 1048576)

let private waitFor (what: string) (signal: SemaphoreSlim) = Expect.isTrue (signal.Wait 120000) what

/// A register that notes what is registered with it, beside what `memory` does.
let private noting (memory: StreamMemory) (opened: BlockingCollection<OpeningStream>) : StreamRegister = {
    memory.Register with
        Register =
            fun stream ->
                opened.Add stream
                memory.Register.Register stream
}

let private close (memory: StreamMemory) (key: string) =
    Served.within (memory.Register.Close key)

let private opening (key: string option) (closesBefore: int64) (close: unit -> unit) : OpeningStream = {
    Key = key
    ClosesBefore = closesBefore
    Close = close
}

/// Register a stream with a memory, and answer what takes it off, or none where it was refused.
let private register (memory: StreamMemory) (stream: OpeningStream) : (unit -> unit) option =
    match Served.within (memory.Register.Register stream) with
    | StreamRegistration.Registered takeOff -> Some takeOff
    | StreamRegistration.Refused -> None

let tests =
    testList "Adapter.Streams" [
        testCase "each piece is with the client before the next is pushed" (fun () ->
            use isRead = new SemaphoreSlim(0)

            let response =
                pushed (fun send -> async {
                    for piece in [ "one"; "two"; "three" ] do
                        do! isRead.WaitAsync() |> Async.AwaitTask
                        let! _ = send (Served.bytesOf piece)
                        ()
                })

            use running =
                mounted (options ()) (hostOf (Handed())) (tableOf [ answering "/a" response ])

            use connection = new Connection(running.Port)
            connection.Send(get "/a")
            // The status and the headers come before any piece is pushed.
            Expect.equal (connection.ReadHead() |> Option.map fst) (Some 200) "the head"

            for piece in [ "one"; "two"; "three"; "" ] do
                isRead.Release() |> ignore
                Expect.equal (connection.ReadChunk()) (Some piece) "the piece, alone")

        testCase "a push waits for a client that does not read" (fun () ->
            use first = new SemaphoreSlim(0)
            use ended = new BlockingCollection<int>()

            // The server gives up a client that takes less than this, and only while a write waits for it. So the pushing
            // ends early where a push waits, and runs to its end where none does.
            use running =
                startWith
                    HttpProtocols.Http1
                    (fun builder ->
                        builder.WebHost.ConfigureKestrel(fun server ->
                            server.Limits.MinResponseDataRate <- MinDataRate(1e9, TimeSpan.FromSeconds 2.))
                        |> ignore)
                    (Adapter.mount
                        (options ())
                        (hostOf (Handed()))
                        (tableOf [ answering "/a" (pushing large 512 first ended) ]))

            use connection = new Connection(running.Port)
            connection.Send(get "/a")
            Expect.isLessThan (next "end" ended) 512 "a push waited, until the server gave the client up")

        testCase "a client that leaves is told of by a push that answers false" (fun () ->
            let handed = Handed()
            let memory = StreamMemory 16
            use first = new SemaphoreSlim(0)
            use ended = new BlockingCollection<int>()

            let running =
                mounted
                    (optionsWith memory.Register)
                    (hostOf handed)
                    (tableOf [ answering "/a" (pushing (Served.bytesOf "piece") forEver first ended) ])

            for leave in
                [
                    fun (connection: Connection) ->
                        connection.Socket.LingerState <- LingerOption(true, 0)
                        connection.Socket.Close()
                    fun connection -> connection.Socket.Shutdown SocketShutdown.Send
                ] do
                use connection = new Connection(running.Port)
                connection.Send(get "/a")
                waitFor "a piece is pushed" first
                leave connection
                next "end" ended |> ignore

                Expect.equal
                    (next "record" handed.Records).Outcome
                    ServeOutcome.Answered
                    "the request had been answered"

            (running :> IDisposable).Dispose()
            Expect.equal memory.Count 0 "no stream is left on the register"
            Expect.equal handed.Failures.Count 0 "a client that leaves is no failure"
            Expect.isEmpty running.Errors "and none is logged")

        testCase "a pushed body that raises is cut off, and the application is told" (fun () ->
            let handed = Handed()
            let memory = StreamMemory 16
            use isRead = new SemaphoreSlim(0)

            let response =
                pushed (fun send -> async {
                    let! _ = send (Served.bytesOf "one")
                    do! isRead.WaitAsync() |> Async.AwaitTask
                    failwith "the function raised"
                })

            let running =
                mounted (optionsWith memory.Register) (hostOf handed) (tableOf [ answering "/a" response ])

            use connection = new Connection(running.Port)
            connection.Send(get "/a")
            Expect.equal (connection.ReadHead() |> Option.map fst) (Some 200) "the head"
            Expect.equal (connection.ReadChunk()) (Some "one") "what was pushed"
            isRead.Release() |> ignore
            Expect.isNone (connection.ReadChunk()) "the client can tell that the body did not end"
            Expect.equal (next "failure" handed.Failures).Message "the function raised" "why it ended"
            (running :> IDisposable).Dispose()
            Expect.equal memory.Count 0 "it is off the register"
            Expect.isEmpty running.Errors "the application was told in one place")

        testCase "a stream is closed by its key, a push that waits is ended, and other streams stay" (fun () ->
            let memory = StreamMemory 16
            use first = new SemaphoreSlim(0)
            use ended = new BlockingCollection<int>()
            use isTold = new SemaphoreSlim(0)

            let other =
                pushed (fun send -> async {
                    first.Release() |> ignore
                    do! isTold.WaitAsync() |> Async.AwaitTask
                    let! _ = send (Served.bytesOf "still here")
                    ()
                })

            let table =
                tableOf [
                    answering "/large" (pushing large forEver first ended)
                    answering "/other" other
                ]

            use running = mounted (optionsWith memory.Register) (hostOf (Handed())) table

            let openAs (user: string) (target: string) =
                let connection = new Connection(running.Port)
                connection.Send(request "GET" target [ "X-User", user ])
                waitFor "it is open" first
                connection

            use ann1 = openAs "ann" "/large"
            use ann2 = openAs "ann" "/large"
            use bob = openAs "bob" "/other"
            Expect.equal memory.Count 3 "three are open"
            close memory "ann"
            next "end" ended |> ignore
            next "end" ended |> ignore

            for connection in [ ann1; ann2 ] do
                Expect.isFalse
                    (connection.Read() |> Option.exists _.IsWhole)
                    "the client can tell that the body did not end"

            isTold.Release() |> ignore
            let came = bob.Read().Value
            Expect.equal (came.Body, came.IsWhole) ("still here", true) "the stream of another key goes on"
            Expect.equal memory.Count 0 "a stream that ended is off the register, by itself or not")

        testCase "a stream whose key was closed while its request was served is not opened" (fun () ->
            let memory = StreamMemory 16
            use pushes = new BlockingCollection<bool>()

            let answer =
                pushed (fun send -> async {
                    let! isThere = send (Served.bytesOf "secret")
                    pushes.Add isThere
                })

            let table =
                tableOf [
                    // The caller is identified, and signs out before the response is opened.
                    route "/late" (fun _ _ -> async {
                        do! memory.Register.Close "ann"
                        return answer
                    })
                    answering "/again" answer
                ]

            use running = mounted (optionsWith memory.Register) (hostOf (Handed())) table

            let ask (user: string) (target: string) =
                exchange running.Port (request "GET" target [ "X-User", user ])

            Expect.isNone (ask "ann" "/late") "nothing is written, not even a status, and the connection is ended"
            Expect.isFalse (next "push" pushes) "the function that pushes is told at its first piece"
            Expect.equal memory.Count 0 "it is not on the register"
            Expect.equal (ask "bob" "/late" |> Option.map _.Body) (Some "secret") "another key is not closed by it"
            Expect.isTrue (next "push" pushes) "and its push is written"

            Expect.equal
                (ask "ann" "/again" |> Option.map _.Body)
                (Some "secret")
                "a caller identified later is let in")

        testCase "a stream is registered under the key of the caller that was identified, or under none" (fun () ->
            let opened = new BlockingCollection<OpeningStream>()
            let asked = new BlockingCollection<string * string option>()
            let handed = Handed()
            let mutable identified = 0

            let options = {
                optionsWith (noting (StreamMemory 16) opened) with
                    StreamKey =
                        fun head user ->
                            asked.Add((head.Target, user))
                            user |> Option.map (fun user -> "session of " + user)
            }

            let host = hostOf handed

            let host = {
                host with
                    Stages = {
                        host.Stages with
                            Identify =
                                fun head ->
                                    Interlocked.Increment &identified |> ignore
                                    host.Stages.Identify head
                    }
            }

            use running =
                mounted options host (tableOf [ answering "/a" (pushed (fun _ -> async.Return())) ])

            for headers, user in
                [
                    [ "X-User", "ann" ], Some "ann"
                    [], None
                    // A credential that is not good is nobody's on a public row.
                    [ "X-User", "bad" ], None
                ] do
                exchange running.Port (request "GET" "/a?q" headers) |> ignore
                Expect.equal (asked.Take()) ("/a?q", user) "the host names the key from the request and the principal"
                Expect.equal (opened.Take()).Key (user |> Option.map (fun user -> "session of " + user)) "the key"

            Expect.equal identified 3 "the caller of each is looked up once")

        testCase "a register or a key that fails makes the request a failure, and nothing is pushed" (fun () ->
            let handed = Handed()
            let mutable isRun = false

            let table = tableOf [ answering "/a" (pushed (fun _ -> async { isRun <- true })) ]

            let failing: AdapterOptions<string> list = [
                optionsWith {
                    (StreamMemory 16).Register with
                        Register = fun _ -> async { return failwith "failed" }
                }
                optionsWith {
                    (StreamMemory 16).Register with
                        ClosesSoFar = fun () -> failwith "failed"
                }
                {
                    options () with
                        StreamKey = fun _ _ -> failwith "failed"
                }
            ]

            for options in failing do
                use running = mounted options (hostOf handed) table
                let came = (exchange running.Port (get "/a")).Value
                Expect.equal (came.Status, came.Body) (500, "") "the library's failure"
                Expect.equal (next "failure" handed.Failures).Message "failed" "the application is told"

            Expect.isFalse isRun "the function is not called")

        testCase "a stream that is closed after its end closes no other request" (fun () ->
            let opened = new BlockingCollection<OpeningStream>()

            let table =
                tableOf [
                    answering "/a" (pushed (fun send -> send (Served.bytesOf "one") |> Async.Ignore))
                    route "/b" (fun _ _ -> async {
                        opened.Take().Close()
                        return Served.answerOf 200 "two"
                    })
                ]

            use running =
                mounted (optionsWith (noting (StreamMemory 16) opened)) (hostOf (Handed())) table

            use connection = new Connection(running.Port)
            connection.Send(get "/a" + get "/b")
            Expect.equal (connection.Read() |> Option.map _.Body) (Some "one") "the stream"
            Expect.equal (connection.Read() |> Option.map _.Body) (Some "two") "the next request on its connection")

        testCase "over HTTP/2 a stream that is closed ends, and its connection stays" (fun () ->
            let memory = StreamMemory 16
            use first = new SemaphoreSlim(0)
            use ended = new BlockingCollection<int>()

            let table =
                tableOf [
                    answering "/large" (pushing large forEver first ended)
                    answering "/after" (Served.answerOf 200 "after")
                ]

            use running =
                startWith
                    HttpProtocols.Http2
                    ignore
                    (Adapter.mount (optionsWith memory.Register) (hostOf (Handed())) table)

            let mutable connections = 0

            use handler =
                new SocketsHttpHandler(
                    ConnectCallback =
                        fun context token ->
                            Interlocked.Increment &connections |> ignore
                            let socket = new Socket(SocketType.Stream, ProtocolType.Tcp)

                            task {
                                do! socket.ConnectAsync(context.DnsEndPoint, token)
                                return new NetworkStream(socket, true) :> Stream
                            }
                            |> ValueTask<Stream>
                )

            use client = new HttpClient(handler)

            let ask (target: string) =
                use message =
                    new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{running.Port}{target}")

                message.Version <- HttpVersion.Version20
                message.VersionPolicy <- HttpVersionPolicy.RequestVersionExact
                message.Headers.Host <- "app.example"
                message.Headers.Add("X-User", "ann")
                client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult()

            use came = ask "/large"
            waitFor "a piece is pushed" first
            close memory "ann"
            next "end" ended |> ignore

            Expect.throws
                (fun () -> came.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult() |> ignore)
                "the client can tell that the body did not end"

            use after = ask "/after"

            Expect.equal
                (after.Content.ReadAsStringAsync().GetAwaiter().GetResult())
                "after"
                "another request is served"

            Expect.equal connections 1 "on the same connection")

        testCase "a memory that no longer knows which keys were closed refuses a stream with a key" (fun () ->
            let memory = StreamMemory 2
            let before = memory.Register.ClosesSoFar()

            let isLetIn key since =
                (register memory (opening key since ignore)).IsSome

            close memory "a"
            Expect.isFalse (isLetIn (Some "a") before) "closed since"
            Expect.isTrue (isLetIn (Some "b") before) "not closed"
            Expect.isTrue (isLetIn (Some "a") (memory.Register.ClosesSoFar())) "closed before, and used again"
            close memory "c"
            close memory "d"
            Expect.isFalse (isLetIn (Some "a") before) "it no longer knows that `a` was closed"
            Expect.isFalse (isLetIn (Some "b") before) "so it cannot tell of `b` either"
            Expect.isTrue (isLetIn None before) "a stream with no key is closed by none"
            Expect.isTrue (isLetIn (Some "b") (before + 1L)) "of what came after the last it forgot, it can tell"
            Expect.throwsT<ArgumentOutOfRangeException> (fun () -> StreamMemory -1 |> ignore) "no fewer than none")

        testCase "a memory keeps its count and its keys while many threads use it" (fun () ->
            let memory = StreamMemory 1000
            let mutable closed = 0
            let mutable missed = 0

            Parallel.For(
                0,
                2000,
                fun i ->
                    let key = $"key {i % 50}"
                    let isClosed = ref false

                    let stream =
                        opening (Some key) (memory.Register.ClosesSoFar()) (fun () -> isClosed.Value <- true)

                    match register memory stream with
                    | None -> Interlocked.Increment &closed |> ignore
                    | Some takeOff ->
                        close memory key

                        // It was on the register, so the close that followed reached it.
                        if not isClosed.Value then
                            Interlocked.Increment &missed |> ignore

                        takeOff ()
            )
            |> ignore

            Expect.equal missed 0 "no close misses a stream that is registered"
            Expect.equal memory.Count 0 "every stream is off"
            Expect.isLessThan closed 2000 "and most were let in"

            let ofOneKey = [
                for _ in 1..3 -> (register memory (opening (Some "k") Int64.MaxValue ignore)).Value
            ]

            ofOneKey.Head()
            Expect.equal memory.Count 2 "one is taken off, and the others of its key stay")
    ]
