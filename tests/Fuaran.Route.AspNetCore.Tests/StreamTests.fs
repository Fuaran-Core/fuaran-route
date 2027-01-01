// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Test family `Adapter.Streams`: pushed responses that wait for their client, that end early, and that are closed by
/// their key.
module Fuaran.Route.AspNetCore.Tests.StreamTests

open System
open System.Collections.Concurrent
open System.IO
open System.IO.Pipelines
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
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Http.Features
open Microsoft.AspNetCore.Server.Kestrel.Core

let private pushed (push: (ReadOnlyMemory<byte> -> Async<bool>) -> Async<unit>) : Response = {
    Status = 200
    Headers = []
    Body = ResponseBody.Pushed push
}

/// Push a piece again and again until a push answers false.
let private pushing (piece: ReadOnlyMemory<byte>) (first: SemaphoreSlim) (ended: BlockingCollection<unit>) =
    pushed (fun send ->
        let rec next (isFirst: bool) = async {
            let! isThere = send piece

            if isFirst then
                first.Release() |> ignore

            if isThere then return! next false else ended.Add(())
        }

        next true)

/// More than the buffers between a server and a client hold, when enough of them are sent.
let private large = ReadOnlyMemory(Array.zeroCreate<byte> 1048576)

let private waitFor (what: string) (signal: SemaphoreSlim) = Expect.isTrue (signal.Wait 120000) what

/// The server's own writer, which notes the last write and the server's answer to it.
[<Sealed>]
type private NotingWriter(server: PipeWriter) =
    inherit PipeWriter()

    /// The last write. It is done once the server has flushed the bytes, or will not.
    member val Last: Task = Task.CompletedTask with get, set

    override this.WriteAsync(bytes, stop) =
        let writing = server.WriteAsync(bytes, stop).AsTask()
        this.Last <- writing
        ValueTask<FlushResult> writing

    override _.FlushAsync stop = server.FlushAsync stop
    override _.GetMemory size = server.GetMemory size
    override _.GetSpan size = server.GetSpan size
    override _.Advance count = server.Advance count
    override _.CancelPendingFlush() = server.CancelPendingFlush()
    override _.Complete why = server.Complete why

/// What a function that pushes can see of its request from outside the adapter.
type private Seen = {
    Writer: NotingWriter
    /// Cancelled when the server says that the client has gone.
    IsGone: CancellationToken
}

/// As `mounted`, with something in front that hands over what can be seen of each request.
let private seeing (seen: BlockingCollection<Seen>) configure (served: ServedSurface<string, string, string>) =
    startWith HttpProtocols.Http1 configure (fun app ->
        app.Use(fun (context: HttpContext) (rest: RequestDelegate) ->
            let server = context.Features.Get<IHttpResponseBodyFeature>()
            let writer = NotingWriter server.Writer

            context.Features.Set<IHttpResponseBodyFeature>
                { new IHttpResponseBodyFeature with
                    member _.Writer = writer
                    member _.Stream = server.Stream
                    member _.DisableBuffering() = server.DisableBuffering()
                    member _.StartAsync stop = server.StartAsync stop
                    member _.CompleteAsync() = server.CompleteAsync()

                    member _.SendFileAsync(path, from, count, stop) =
                        server.SendFileAsync(path, from, count, stop)
                }

            seen.Add {
                Writer = writer
                IsGone = context.RequestAborted
            }

            rest.Invoke context)
        |> ignore

        Adapter.mount (options ()) (hostOf (Handed())) served app)

/// Push a large piece, and answer whether the client is there. It raises where the push answered before the server was done
/// with the piece, and where the push began after the server had said that the client is gone and still answers that it is
/// there. Neither turns on how long anything takes.
let private pushSeen (seen: Seen) (send: ReadOnlyMemory<byte> -> Async<bool>) : Async<bool> = async {
    let wasGone = seen.IsGone.IsCancellationRequested
    let! isThere = send large

    if not seen.Writer.Last.IsCompleted then
        failwith "a push answered while the server still held its piece"

    if wasGone && isThere then
        failwith "a push answered that the client is there after the server had said that it is gone"

    return isThere
}

/// A register that notes what is registered with it, beside what `memory` does.
let private noting (memory: StreamMemory) (opened: BlockingCollection<OpeningStream<string>>) : StreamRegister<string> = {
    Begin =
        fun head -> async {
            let! register = (byUser memory).Begin head

            return
                fun stream ->
                    opened.Add stream
                    register stream
        }
}

let private head: RequestHead = {
    Method = "GET"
    Target = "/a"
    Headers = []
    UnannouncedBody = false
}

/// Begin a request with a memory. What is answered registers a stream by its key, and answers what takes it off, or none
/// where it was refused.
let private beginWith (memory: StreamMemory) : string option -> (unit -> unit) -> (unit -> unit) option =
    let register = Served.within ((byUser memory).Begin head)

    fun key close ->
        match Served.within (register { Principal = key; Close = close }) with
        | StreamRegistration.Registered takeOff -> Some takeOff
        | StreamRegistration.Refused -> None

/// As `mounted`, with something in front that says when a request's client is known to be gone, and when the adapter is
/// done with a request.
let private watched
    (ended: BlockingCollection<unit>)
    (isGone: SemaphoreSlim)
    (options: AdapterOptions<string>)
    (host: ServeHost<string, string, string>)
    (served: ServedSurface<string, string, string>)
    : Application =
    startWith HttpProtocols.Http1 ignore (fun app ->
        app.Use(fun (context: HttpContext) (rest: RequestDelegate) ->
            task {
                use _ = context.RequestAborted.Register(fun () -> isGone.Release() |> ignore)
                do! rest.Invoke context
                ended.Add(())
            }
            :> Task)
        |> ignore

        Adapter.mount options host served app)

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
            use seen = new BlockingCollection<Seen>()
            use ended = new BlockingCollection<Result<unit, string>>()
            let pieces = 32

            let response =
                pushed (fun send -> async {
                    let here = next "request" seen

                    let! outcome =
                        async {
                            for _ in 1..pieces do
                                let! isThere = pushSeen here send
                                Expect.isTrue isThere "the client is there"
                        }
                        |> Async.Catch

                    ended.Add(
                        match outcome with
                        | Choice1Of2() -> Ok()
                        | Choice2Of2 why -> Error why.Message
                    )
                })

            // No least rate of reading, so the server does not give the client up however slow the machine is.
            use running =
                seeing
                    seen
                    (fun builder ->
                        builder.WebHost.ConfigureKestrel(fun server -> server.Limits.MinResponseDataRate <- null)
                        |> ignore)
                    (tableOf [ answering "/a" response ])

            use connection = new Connection(running.Port)
            connection.Send(get "/a")
            Expect.equal (connection.ReadHead() |> Option.map fst) (Some 200) "the head"

            let rec count (read: int) =
                match connection.ReadChunk() with
                | Some "" -> Some read
                | Some text -> count (read + text.Length)
                | None -> None

            let read = count 0
            Expect.equal (next "end" ended) (Ok()) "each push waited until the server was done with its piece"
            Expect.equal read (Some(pieces * large.Length)) "the whole body came")

        testCase "a client that the server gives up is told of by a push that answers false" (fun () ->
            use seen = new BlockingCollection<Seen>()
            use ended = new BlockingCollection<Result<bool, string>>()

            // How many pushes answer true is not looked at: the server says that the client has gone some time after it let
            // go of the push that waited, and a push between the two is answered as if the client were there.
            let response =
                pushed (fun send -> async {
                    let here = next "request" seen

                    let rec untilTold () = async {
                        let! isThere = pushSeen here send
                        if isThere then return! untilTold () else return! send large
                    }

                    let! outcome = Async.Catch(untilTold ())

                    ended.Add(
                        match outcome with
                        | Choice1Of2 isThere -> Ok isThere
                        | Choice2Of2 why -> Error why.Message
                    )
                })

            // The server gives up a client that takes less than this, and only while a write waits for it. This one reads
            // nothing, so the pushing ends only where a push was held for it.
            use running =
                seeing
                    seen
                    (fun builder ->
                        builder.WebHost.ConfigureKestrel(fun server ->
                            server.Limits.MinResponseDataRate <- MinDataRate(1e9, TimeSpan.FromSeconds 2.))
                        |> ignore)
                    (tableOf [ answering "/a" response ])

            use connection = new Connection(running.Port)
            connection.Send(get "/a")
            Expect.equal (next "end" ended) (Ok false) "the pushing was told, and the push after that one is told too")

        testCase "a client that leaves is told of by a push that answers false" (fun () ->
            let handed = Handed()
            let memory = StreamMemory 16
            use first = new SemaphoreSlim(0)
            use ended = new BlockingCollection<unit>()

            let running =
                mounted
                    (optionsWith (byUser memory))
                    (hostOf handed)
                    (tableOf [ answering "/a" (pushing (Served.bytesOf "piece") first ended) ])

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
                next "end" ended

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
                mounted (optionsWith (byUser memory)) (hostOf handed) (tableOf [ answering "/a" response ])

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
            use ended = new BlockingCollection<unit>()
            use isTold = new SemaphoreSlim(0)

            let other =
                pushed (fun send -> async {
                    first.Release() |> ignore
                    do! isTold.WaitAsync() |> Async.AwaitTask
                    let! _ = send (Served.bytesOf "still here")
                    ()
                })

            let table =
                tableOf [ answering "/large" (pushing large first ended); answering "/other" other ]

            use running = mounted (optionsWith (byUser memory)) (hostOf (Handed())) table

            let openAs (user: string) (target: string) =
                let connection = new Connection(running.Port)
                connection.Send(request "GET" target [ "X-User", user ])
                waitFor "it is open" first
                connection

            use ann1 = openAs "ann" "/large"
            use ann2 = openAs "ann" "/large"
            use bob = openAs "bob" "/other"
            Expect.equal memory.Count 3 "three are open"
            memory.Close "ann"
            next "end" ended
            next "end" ended

            for connection in [ ann1; ann2 ] do
                Expect.isFalse
                    (connection.Read() |> Option.exists _.IsWhole)
                    "the client can tell that the body did not end"

            isTold.Release() |> ignore
            let came = bob.Read().Value
            Expect.equal (came.Body, came.IsWhole) ("still here", true) "the stream of another key goes on"
            Expect.equal memory.Count 0 "a stream that ended is off the register, by itself or not")

        testCase "a stream whose key was closed while its request was served is not opened and not run" (fun () ->
            let memory = StreamMemory 16
            use ended = new BlockingCollection<unit>()
            use isGone = new SemaphoreSlim(0)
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
                        memory.Close "ann"
                        return answer
                    })
                    answering "/identified-late" answer
                    answering "/again" answer
                ]

            let host = hostOf (Handed())

            let host = {
                host with
                    Stages = {
                        host.Stages with
                            Identify =
                                fun head -> async {
                                    let! identity = host.Stages.Identify head

                                    // The caller is found, and signs out before the stage answers.
                                    if head.Target = "/identified-late" then
                                        memory.Close "ann"

                                    return identity
                                }
                    }
            }

            use running = watched ended isGone (optionsWith (byUser memory)) host table

            /// What came, once the adapter is done with the request: a function it runs has then run.
            let ask (user: string) (target: string) =
                let came = exchange running.Port (request "GET" target [ "X-User", user ])
                next "end" ended
                came

            for target in [ "/late"; "/identified-late" ] do
                Expect.isNone (ask "ann" target) "nothing is written, not even a status, and the connection is ended"

            Expect.equal pushes.Count 0 "the function that pushes did not run"
            Expect.equal memory.Count 0 "it is not on the register"
            Expect.equal (ask "bob" "/late" |> Option.map _.Body) (Some "secret") "another key is not closed by it"
            Expect.isTrue (next "push" pushes) "and its push is written"

            Expect.equal
                (ask "ann" "/again" |> Option.map _.Body)
                (Some "secret")
                "a caller identified later is let in")

        testCase "a function that pushes is not run where its stream ends before the response is begun" (fun () ->
            let handed = Handed()
            use ended = new BlockingCollection<unit>()
            use isAsked = new SemaphoreSlim(0)
            use isGone = new SemaphoreSlim(0)
            let mutable isRun = false
            let mutable takenOff = 0
            let table = tableOf [ answering "/a" (pushed (fun _ -> async { isRun <- true })) ]

            /// Ask for a stream whose register does `opening` before it answers that the stream is registered, while the
            /// client does `client`.
            let ask (why: string) (opening: OpeningStream<string> -> Async<unit>) (client: Connection -> unit) =
                let options =
                    optionsWith {
                        Begin =
                            fun _ -> async {
                                return
                                    fun stream -> async {
                                        do! opening stream
                                        return StreamRegistration.Registered(fun () -> takenOff <- takenOff + 1)
                                    }
                            }
                    }

                use running = watched ended isGone options (hostOf handed) table
                use connection = new Connection(running.Port)
                connection.Send(get "/a")
                client connection
                next "end" ended
                Expect.isFalse isRun $"{why}: the function did not run"

            ask
                "the client has gone"
                (fun _ -> async {
                    isAsked.Release() |> ignore
                    do! isGone.WaitAsync() |> Async.AwaitTask
                })
                (fun connection ->
                    waitFor "the register is asked" isAsked
                    connection.Socket.LingerState <- LingerOption(true, 0)
                    connection.Socket.Close())

            ask "the stream is closed" (fun stream -> async { stream.Close() }) (fun connection ->
                Expect.isNone (connection.Read()) "nothing is written")

            Expect.equal takenOff 2 "each stream is off the register"
            Expect.equal handed.Failures.Count 0 "and neither is a failure")

        testCase "a stream is registered under the key of the caller that was identified, or under none" (fun () ->
            let asked = new BlockingCollection<string * string option>()
            let handed = Handed()
            let memory = StreamMemory 16
            use isClosed = new SemaphoreSlim(0)
            let mutable identified = 0

            let options =
                optionsWith (
                    memory.KeyedBy(fun head user ->
                        asked.Add((head.Target, user))
                        user |> Option.map (fun user -> "session of " + user))
                )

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

            let response =
                pushed (fun send -> async {
                    let! _ = send (Served.bytesOf "one")
                    do! isClosed.WaitAsync() |> Async.AwaitTask
                    let! _ = send (Served.bytesOf "two")
                    ()
                })

            use running = mounted options host (tableOf [ answering "/a" response ])

            for headers, user in
                [
                    [ "X-User", "ann" ], Some "ann"
                    [], None
                    // A credential that is not good is nobody's on a public row.
                    [ "X-User", "bad" ], None
                ] do
                use connection = new Connection(running.Port)
                connection.Send(request "GET" "/a?q" headers)
                Expect.equal (connection.ReadHead() |> Option.map fst) (Some 200) "the head"
                Expect.equal (connection.ReadChunk()) (Some "one") "it is open"
                Expect.equal (asked.Take()) ("/a?q", user) "the host names the key from the request and the principal"
                memory.Close "session of ann"
                isClosed.Release() |> ignore

                Expect.equal
                    (connection.ReadChunk())
                    (if user.IsSome then None else Some "two")
                    "the key closes the streams that are under it"

            Expect.equal identified 3 "the caller of each is looked up once")

        testCase "a stream that nothing closes is one whose host said so" (fun () ->
            let memory = StreamMemory 16
            use isRead = new SemaphoreSlim(0)

            let response =
                pushed (fun send -> async {
                    let! _ = send (Served.bytesOf "one")
                    do! isRead.WaitAsync() |> Async.AwaitTask
                    memory.Close "ann"
                    let! _ = send (Served.bytesOf "two")
                    ()
                })

            // With the register and its key apart, a host that gave the one and left the other out had the second of these.
            for streams, comes in [ byUser memory, None; StreamRegister.closedByNothing, Some "two" ] do
                use running =
                    mounted (optionsWith streams) (hostOf (Handed())) (tableOf [ answering "/a" response ])

                use connection = new Connection(running.Port)
                connection.Send(request "GET" "/a" [ "X-User", "ann" ])
                Expect.equal (connection.ReadHead() |> Option.map fst) (Some 200) "the head"
                Expect.equal (connection.ReadChunk()) (Some "one") "it is open"
                isRead.Release() |> ignore
                Expect.equal (connection.ReadChunk()) comes "what comes after the close")

        testCase "a register or a key that fails makes the request a failure, and nothing is pushed" (fun () ->
            let handed = Handed()
            let mutable isRun = false

            let table = tableOf [ answering "/a" (pushed (fun _ -> async { isRun <- true })) ]

            let failing: StreamRegister<string> list = [
                { Begin = fun _ -> failwith "failed" }
                {
                    Begin = fun _ -> async { return failwith "failed" }
                }
                {
                    Begin = fun _ -> async { return fun _ -> failwith "failed" }
                }
                {
                    Begin = fun _ -> async { return fun _ -> async { return failwith "failed" } }
                }
                (StreamMemory 16).KeyedBy(fun _ _ -> failwith "failed")
            ]

            for streams in failing do
                use running = mounted (optionsWith streams) (hostOf handed) table
                let came = (exchange running.Port (get "/a")).Value
                Expect.equal (came.Status, came.Body) (500, "") "the library's failure"
                Expect.equal (next "failure" handed.Failures).Message "failed" "the application is told"

            Expect.isFalse isRun "the function is not called")

        testCase "a stream that is closed after its end closes no other request" (fun () ->
            let opened = new BlockingCollection<OpeningStream<string>>()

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

        testCase
            "over HTTP/2 each piece is with the client before the next is pushed, and an empty one ends nothing"
            (fun () ->
                use isRead = new SemaphoreSlim(0)
                let pushes = ResizeArray()

                let response =
                    pushed (fun send -> async {
                        for piece in [ "one"; ""; "two" ] do
                            do! isRead.WaitAsync() |> Async.AwaitTask
                            let! isThere = send (Served.bytesOf piece)
                            pushes.Add isThere
                    })

                use running =
                    startWith
                        HttpProtocols.Http2
                        ignore
                        (Adapter.mount (options ()) (hostOf (Handed())) (tableOf [ answering "/a" response ]))

                use client = http2Client ignore
                // The status and the headers come before any piece is pushed.
                use came = askOverHttp2 client running.Port HttpMethod.Get "/a" ("X-User", "ann")
                use body = new StreamReader(came.Content.ReadAsStream())
                let text = Array.zeroCreate<char> 3

                for piece in [ "one"; "two" ] do
                    // The empty piece is let go with the one after it.
                    isRead.Release(if piece = "one" then 1 else 2) |> ignore
                    Expect.equal (body.ReadBlock(text, 0, 3)) 3 "a piece came"
                    Expect.equal (String text) piece "the piece, alone"

                Expect.equal (body.ReadToEnd()) "" "and the end"
                Expect.sequenceEqual pushes [ true; true; true ] "the client is there for each")

        testCase "over HTTP/2 a stream that is closed ends, and its connection stays" (fun () ->
            let memory = StreamMemory 16
            use pushes = new BlockingCollection<bool>()

            // The client reads nothing, so the second push waits until the stream is closed.
            let waiting =
                pushed (fun send -> async {
                    for piece in [ Served.bytesOf "piece"; large ] do
                        let! isThere = send piece
                        pushes.Add isThere
                })

            let table =
                tableOf [ answering "/large" waiting; answering "/after" (Served.answerOf 200 "after") ]

            use running =
                startWith
                    HttpProtocols.Http2
                    ignore
                    (Adapter.mount (optionsWith (byUser memory)) (hostOf (Handed())) table)

            let mutable connections = 0

            use client = http2Client (fun () -> Interlocked.Increment &connections |> ignore)

            let ask target =
                askOverHttp2 client running.Port HttpMethod.Get target ("X-User", "ann")

            use came = ask "/large"
            Expect.isTrue (next "push" pushes) "a piece is pushed"
            memory.Close "ann"
            Expect.isFalse (next "push" pushes) "the push that waits is ended"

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
            let first = beginWith memory

            let isLetIn register key =
                (register key ignore: (unit -> unit) option).IsSome

            memory.Close "a"
            let second = beginWith memory
            Expect.isFalse (isLetIn first (Some "a")) "closed since"
            Expect.isTrue (isLetIn first (Some "b")) "not closed"
            Expect.isTrue (isLetIn second (Some "a")) "closed before, and used again"
            memory.Close "c"
            memory.Close "d"
            Expect.isFalse (isLetIn first (Some "a")) "it no longer knows that `a` was closed"
            Expect.isFalse (isLetIn first (Some "b")) "so it cannot tell of `b` either"
            Expect.isTrue (isLetIn first None) "a stream with no key is closed by none"
            Expect.isTrue (isLetIn second (Some "b")) "of what came after the last it forgot, it can tell"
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

                    match beginWith memory (Some key) (fun () -> isClosed.Value <- true) with
                    | None -> Interlocked.Increment &closed |> ignore
                    | Some takeOff ->
                        memory.Close key

                        // It was on the register, so the close that followed reached it.
                        if not isClosed.Value then
                            Interlocked.Increment &missed |> ignore

                        takeOff ()
            )
            |> ignore

            Expect.equal missed 0 "no close misses a stream that is registered"
            Expect.equal memory.Count 0 "every stream is off"
            Expect.isLessThan closed 2000 "and most were let in"

            let ofOneKey = [ for _ in 1..3 -> (beginWith memory (Some "k") ignore).Value ]

            ofOneKey.Head()
            Expect.equal memory.Count 2 "one is taken off, and the others of its key stay")
    ]
