// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Test family `Sessions.Streams`: the open streams of a session, and what ends them.
module Fuaran.Route.Identity.Tests.StreamTests

open System
open System.Collections.Concurrent
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Expecto
open Fuaran.Identity
open Fuaran.Route
open Fuaran.Route.AspNetCore.Tests
open Fuaran.Route.AspNetCore.Tests.Hosting
open Fuaran.Route.Identity.Tests.Site
open Microsoft.AspNetCore.Server.Kestrel.Core

/// A stream that is open: the client that reads it, and the function that pushes it.
type private Opened = {
    Client: Wire.Connection
    Stream: Stream
}

let private opens (site: Site) (headers: (string * string) list) : Opened =
    let connection = new Wire.Connection(site.Port)
    connection.Send(request "GET" "/open" headers)
    Expect.equal (connection.ReadHead() |> Option.map fst) (Some 200) "the stream is opened"

    {
        Client = connection
        Stream = next "stream" site.Opened
    }

let private isOpen (what: string) (opened: Opened) =
    Expect.isTrue (opened.Stream.Push "piece") what
    Expect.equal (opened.Client.ReadChunk()) (Some "piece") what

/// It was cut off, and a piece that is pushed after that reaches nobody.
let private isClosed (what: string) (opened: Opened) =
    Expect.equal (opened.Client.ReadChunk()) None what
    Expect.isFalse (opened.Stream.Push "late") what
    Expect.isTrue (opened.Client.HasEnded()) what

/// Wait until no stream is on the register.
let private untilNone (site: Site) =
    until "no stream is registered" (fun () -> site.Connections.Count = 0)

/// Move the clock of the sweeps by the time between two, and wait until the sweep that began is done.
let private sweep (site: Site) =
    site.UntilSweepIsDue()
    site.SweepClock.Advance sweepEvery
    site.UntilSweepIsDue()

let tests =
    testList "Sessions.Streams" [
        testCase "a sign-out closes every stream of its session, and no other's" (fun () ->
            use site = new Site(setup)
            let here, there, ben = site.SignIn "ann", site.SignIn "ann", site.SignIn "ben"
            let mine = [ opens site [ cookie here ]; opens site [ cookie here ] ]
            let others = [ opens site [ cookie there ]; opens site [ cookie ben ]; opens site [] ]
            mine @ others |> List.iter (isOpen "before the sign-out")
            Expect.equal (ask site "POST" "/sign-out" [ cookie here ]).Status 200 "signed out"
            mine |> List.iter (isClosed "a stream of the session")

            others
            |> List.iter (isOpen "another session of the same person, another person, and nobody"))

        testCase "over HTTP/2 a sign-out closes its session's stream, and the connection stays" (fun () ->
            use site =
                new Site(
                    {
                        setup with
                            Protocols = HttpProtocols.Http2
                    }
                )

            let connects = ref 0
            use client = http2Client (fun () -> Interlocked.Increment connects |> ignore)
            let send = askOverHttp2 client site
            let ann, ben = site.SignIn "ann", site.SignIn "ben"

            let opens session =
                let came = send HttpMethod.Get "/open" session
                came, came.Content.ReadAsStream(), next "stream" site.Opened

            let read (from: System.IO.Stream) =
                let bytes = Array.zeroCreate<byte> 5
                use late = new CancellationTokenSource(120000)
                from.ReadExactlyAsync(bytes, late.Token).AsTask().GetAwaiter().GetResult()
                Text.Encoding.UTF8.GetString bytes

            let hers, herBody, herStream = opens ann
            let his, hisBody, hisStream = opens ben
            use _ = hers
            use _ = his
            Expect.isTrue (herStream.Push "piece") "before the sign-out"
            Expect.equal (read herBody) "piece" "before the sign-out"

            use signedOut = send HttpMethod.Post "/sign-out" ann
            Expect.equal signedOut.StatusCode HttpStatusCode.OK "signed out"
            Expect.throwsT<HttpProtocolException> (fun () -> read herBody |> ignore) "her stream is cut off"
            Expect.isFalse (herStream.Push "late!") "and a later piece reaches nobody"
            Expect.isTrue (hisStream.Push "still") "his is open"
            Expect.equal (read hisBody) "still" "his is open"
            Expect.equal connects.Value 1 "on the one connection")

        testCase "a revocation by its identifier, and the sign-in that replaces a session, close its streams" (fun () ->
            use site = new Site(setup)
            let other = opens site [ cookie (site.SignIn "ben") ]

            for ends in [ site.Revoke; (fun session -> site.SignInOver(session, "ann")) ] do
                let session = site.SignIn "ann"
                let opened = opens site [ cookie session ]
                isOpen "before" opened
                ends session
                isClosed "the session has ended" opened
                isOpen "another session's" other)

        testCase "a stream whose session ended after its caller was identified is not opened" (fun () ->
            // A handler runs after identify, and its stream is registered once it has answered.
            let ends = ref ignore
            let hasRun = ref false

            let row =
                publicRow "/ends" (fun _ _ -> async {
                    ends.Value()

                    return {
                        Status = 200
                        Headers = []
                        Body = ResponseBody.Pushed(fun _ -> async { hasRun.Value <- true })
                    }
                })

            use site = new Site({ setup with Rows = [ row ] })

            for what, end' in
                [
                    "signed out", site.Revoke
                    "replaced", (fun session -> site.SignInOver(session, "ann"))
                    "expired", (fun _ -> site.Now <- absoluteLimit)
                ] do
                let session = site.SignIn "ann"
                ends.Value <- fun () -> end' session
                use connection = new Wire.Connection(site.Port)
                connection.Send(request "GET" "/ends" [ cookie session ])
                Expect.isNone (connection.Read()) what
                Expect.isFalse hasRun.Value "and its function is not run"
                untilNone site)

        testCase "a stream is on the register while its session is looked up" (fun () ->
            use site = new Site(setup)
            let ann = site.SignIn "ann"
            let registered = ConcurrentQueue<int>()

            // The first look-up is identify's, and the second the register's. Were the session to end between that one and a
            // later registration, nothing would close the stream.
            site.Store.Finding <- fun _ -> async { registered.Enqueue site.Connections.Count }
            opens site [ cookie ann ] |> isOpen "the session is good"
            Expect.equal (List.ofSeq registered) [ 0; 1 ] "at each look-up")

        testCase "a look-up that raises makes the request a failure, and leaves no stream registered" (fun () ->
            use site = new Site(setup)
            let ann = site.SignIn "ann"
            let why = InvalidOperationException "the store is down"
            let asked = ref 0

            // The first look-up is identify's, and the second the register's.
            site.Store.Finding <-
                fun _ -> async {
                    if Interlocked.Increment asked = 2 then
                        raise why
                }

            let came = ask site "GET" "/open" [ cookie ann ]
            Expect.equal (came.Status, setCookies came) (500, []) "a failure, and the cookie stays"
            Expect.equal (next "failure" site.Handed.Failures) why "the application is told"
            Expect.equal site.Connections.Count 0 "nothing is registered")

        testCase "a stream that has ended is off the register" (fun () ->
            use site = new Site(setup)
            let opened = opens site [ cookie (site.SignIn "ann") ]
            Expect.equal site.Connections.Count 1 "while it is open"
            opened.Client.Socket.Close()

            // The server says some time after it that the client has gone.
            while opened.Stream.Push "piece" do
                ()

            untilNone site)

        testCase
            "a stream of nobody, of a visitor's session or of a session that is not good is under no session"
            (fun () ->
                use site = new Site(setup)
                let visitor, ended = site.Visit(), site.SignIn "ann"
                site.Revoke ended

                let streams = [ opens site []; opens site [ cookie visitor ]; opens site [ cookie ended ] ]

                Expect.equal (streams |> List.map _.Stream.Caller) [ "nobody"; "nobody"; "nobody" ] "whose they are"
                Expect.equal site.Connections.Count 0 "none is registered"
                site.SignInOver(visitor, "ann")

                streams
                |> List.iter (isOpen "a visitor who signs in keeps the stream that nobody's was"))

        testCase
            "the sweep that the package runs closes the streams of a session that has expired, and no other's"
            (fun () ->
                use site = new Site(setup)
                let ann = opens site [ cookie (site.SignIn "ann") ]
                site.Now <- absoluteLimit / 2L
                let ben = opens site [ cookie (site.SignIn "ben") ]
                site.Now <- absoluteLimit
                sweep site
                isClosed "the session has expired" ann
                isOpen "the later one has not" ben)

        testCase "a sweep counts a session with an open stream as used" (fun () ->
            use site = new Site(setup)
            let watched, left = site.SignIn "ann", site.SignIn "ann"
            let opened = opens site [ cookie watched ]

            // Each wait is shorter than the idle limit, and the two together are longer.
            for _ in 1..2 do
                site.Now <- site.Now + idleLimit * 3L / 4L
                sweep site

            isOpen "it is still open" opened
            Expect.equal (get site "/private" [ cookie watched ]) (200, "ann") "the session that was watched is good"
            Expect.equal (get site "/private" [ cookie left ]) (401, "") "the one that was not is idle")

        testCase "a sweep that fails is told, and the next one closes what has expired" (fun () ->
            use site = new Site(setup)
            let opened = opens site [ cookie (site.SignIn "ann") ]
            let why = InvalidOperationException "the store is down"
            site.Now <- absoluteLimit
            site.Store.Finding <- fun _ -> async { return raise why }
            sweep site
            Expect.equal (next "failure of a sweep" site.SweepFailures) why "the application is told"
            isOpen "nothing is closed by a sweep that failed" opened
            site.Store.Finding <- fun _ -> async.Return()
            sweep site
            isClosed "the next sweep" opened)

        testCase "one sweep runs at a time, and none once the application has stopped" (fun () ->
            use site = new Site(setup)
            let opened = opens site [ cookie (site.SignIn "ann") ]
            use asked = new SemaphoreSlim(0)

            let released =
                TaskCompletionSource TaskCreationOptions.RunContinuationsAsynchronously

            site.UntilSweepIsDue()

            site.Store.Finding <-
                fun _ -> async {
                    asked.Release() |> ignore
                    do! Async.AwaitTask released.Task
                }

            site.SweepClock.Advance sweepEvery
            Expect.isTrue (asked.Wait 120000) "the sweep has begun"
            Expect.equal site.SweepClock.Waiting 0 "no other is waited for while it runs"
            released.SetResult()
            site.UntilSweepIsDue()
            isOpen "the session stands" opened
            site.Stop()
            Expect.equal site.SweepClock.Waiting 0 "none is waited for after the end")
    ]
