// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Test family `Sessions.SignIn`: a handler that signs somebody in or out.
module Fuaran.Route.Identity.Tests.SignInTests

open System
open System.Collections.Concurrent
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Expecto
open Fuaran.Identity
open Fuaran.Identity.AspNetCore
open Fuaran.Route
open Fuaran.Route.Tests
open Fuaran.Route.AspNetCore.Tests
open Fuaran.Route.AspNetCore.Tests.Hosting
open Fuaran.Route.Identity
open Fuaran.Route.Identity.Tests.Site
open Microsoft.AspNetCore.Server.Kestrel.Core

/// The session that the one line sets, with the attributes the library gives its cookie.
let private sessionIn (lines: string list) : string =
    match lines with
    | [ line ] ->
        let session = line.Split(';').[0].Substring(cookieName.Length + 1)
        Expect.equal line $"{cookieName}={session}; path=/; secure; samesite=lax; httponly" "the cookie that is set"
        session
    | lines -> failtestf "one line sets the cookie, and there were %A" lines

/// Whether a session is good, and whose.
let private isOf (site: Site) (name: string) (session: string) =
    Expect.equal (get site "/private" [ cookie session ]) (200, name) $"it is {name}'s"

let private isNoMore (site: Site) (session: string) =
    Expect.equal (get site "/private" [ cookie session ]) (401, "") "it is no longer good"

let private test = SessionMethod.Custom "test"

let tests =
    testList "Sessions.SignIn" [
        testCase
            "a sign-in sets the cookie of a new session, and ends the one the browser had and its streams"
            (fun () ->
                use site = new Site(setup)
                let old, elsewhere, visitor = site.SignIn "ann", site.SignIn "ann", site.Visit()
                let mine, other = opens site [ cookie old ], opens site [ cookie elsewhere ]
                let came = ask site "POST" "/sign-in/ben" [ cookie old ]
                Expect.equal came.Status 200 "signed in"
                sessionIn (setCookies came) |> isOf site "ben"
                Expect.equal (cacheControl came) [ "no-store" ] "no cache may keep it, whatever the handler said"
                isNoMore site old
                isClosed "a stream of the session that ended" mine
                isOf site "ann" elsewhere
                isOpen "a stream of another session" other

                for headers in [ []; [ cookie visitor ] ] do
                    ask site "POST" "/sign-in/ann" headers
                    |> setCookies
                    |> sessionIn
                    |> isOf site "ann"

                Expect.isNone (site.Store.Record visitor) "the visitor's session has ended")

        testCase "a sign-in over a session that is not good sets one cookie, which is the new one" (fun () ->
            use site = new Site(setup)
            let ended = site.SignIn "ann"
            site.Revoke ended

            for session in [ ended; "no-such-session"; "not!a!session" ] do
                ask site "POST" "/sign-in/ann" [ cookie session ]
                |> setCookies
                |> sessionIn
                |> isOf site "ann")

        testCase "over HTTP/2 a sign-in sets the cookie of a new session" (fun () ->
            use site =
                new Site(
                    {
                        setup with
                            Protocols = HttpProtocols.Http2
                    }
                )

            use client = http2Client ignore
            let old = site.SignIn "ann"
            use came = askOverHttp2 client site HttpMethod.Post "/sign-in/ben" old
            let session = came.Headers.GetValues "Set-Cookie" |> List.ofSeq |> sessionIn
            use seen = askOverHttp2 client site HttpMethod.Get "/private" session
            Expect.equal (seen.Content.ReadAsStringAsync().GetAwaiter().GetResult()) "ben" "it is good"
            use refused = askOverHttp2 client site HttpMethod.Get "/private" old
            Expect.equal (int refused.StatusCode) 401 "the old one is not")

        testCase
            "a sign-out ends its session and clears the cookie, and so it does with no session that is good"
            (fun () ->
                use site = new Site(setup)

                let ann, elsewhere, visitor, ended =
                    site.SignIn "ann", site.SignIn "ann", site.Visit(), site.SignIn "ann"

                site.Revoke ended
                let opened = [ opens site [ cookie visitor ]; opens site [ cookie elsewhere ] ]

                for headers in
                    [
                        [ cookie ann ]
                        []
                        [ cookie visitor ]
                        [ cookie ended ]
                        [ cookie "no-such-session" ]
                        [ cookie "not!a!session" ]
                    ] do
                    let came = ask site "POST" "/sign-out" headers
                    Expect.equal (came.Status, setCookies came) (200, [ cleared ]) "the cookie is cleared, once"
                    Expect.equal (cacheControl came) [ "no-store" ] "and no cache may keep that"

                isNoMore site ann
                Expect.isTrue (site.Store.Record visitor).Value.Revoked "the visitor's session has ended too"
                opened |> List.iter (isOpen "the streams of nobody and of another session"))

        testCase
            "a stream that is opened after a sign-in is the new session's, and after a sign-out nobody's"
            (fun () ->
                use site = new Site(setup)
                let old = site.SignIn "ann"
                let opened = opensAt site "/sign-in/ben/open" [ cookie old ]
                let session = sessionIn (Wire.contentsOf "Set-Cookie" opened.Headers)
                isOf site "ben" session
                isOpen "the session it was opened under has ended, and it is not that one's" opened
                Expect.equal site.Connections.Count 1 "it is registered"
                ask site "POST" "/sign-out" [ cookie session ] |> ignore
                isClosed "the new session has ended" opened
                let ann = site.SignIn "ann"
                let opened = opensAt site "/sign-out/open" [ cookie ann ]
                Expect.equal (Wire.contentsOf "Set-Cookie" opened.Headers) [ cleared ] "the cookie is cleared"
                isNoMore site ann
                isOpen "no session ends it" opened
                Expect.equal site.Connections.Count 0 "and it is registered under none")

        testCase "a second sign-in or sign-out in one request is of the session that the first one left" (fun () ->
            let begun = ConcurrentQueue<string>()

            let rows (sessions: Sessions<string>) = [
                publicRow "/twice" (fun _ _ -> async {
                    do! sessions.SignIn (subjectOf "ann") test
                    do! sessions.SignIn (subjectOf "ben") test
                    return whole [] ""
                })
                publicRow "/in-and-out" (fun _ _ -> async {
                    do! sessions.SignIn (subjectOf "ann") test
                    do! sessions.SignOut()
                    return whole [] ""
                })
                publicRow "/out-and-in" (fun _ _ -> async {
                    do! sessions.SignOut()
                    do! sessions.SignIn (subjectOf "ben") test
                    return whole [] ""
                })
            ]

            use site = new Site({ setup with Rows = rows })
            let old = site.SignIn "ann"

            // Identify stores that the old session was used.
            site.Store.Putting <-
                fun record -> async {
                    if record.Id <> SessionId old then
                        begun.Enqueue(SessionId.value record.Id)
                }

            let last = ask site "POST" "/twice" [ cookie old ] |> setCookies |> sessionIn

            match List.ofSeq begun with
            | [ first; second ] ->
                Expect.equal second last "the cookie is that of the last"
                isNoMore site first
                isOf site "ben" last
            | sessions -> failtestf "two sessions were begun, and there were %A" sessions

            begun.Clear()
            Expect.equal (setCookies (ask site "POST" "/in-and-out" [])) [ cleared ] "the cookie is cleared"
            begun |> Seq.iter (isNoMore site)
            let out = ask site "POST" "/out-and-in" [ cookie last ] |> setCookies |> sessionIn
            isOf site "ben" out
            isNoMore site last)

        testCase
            "a store that raises while somebody is signed in or out makes the request a failure, and the cookie stays"
            (fun () ->
                use site = new Site(setup)
                let why = InvalidOperationException "the store is down"
                let raises _ = async { return raise why }

                /// Ask with a session, a stream of it open, and the store failing at one act. Identify has the first look-up.
                let failing (target: string) (fail: unit -> unit) =
                    let ann = site.SignIn "ann"
                    let opened = opens site [ cookie ann ]
                    fail ()
                    let came = ask site "POST" target [ cookie ann ]
                    site.Store.Finding <- fun _ -> async.Return()
                    site.Store.Putting <- fun _ -> async.Return()
                    site.Store.Removing <- fun _ -> async.Return()
                    Expect.equal (came.Status, setCookies came) (500, []) "a failure, and the cookie stays"
                    Expect.equal (next "failure" site.Handed.Failures) why "the application is told"
                    isOpen "nothing is closed" opened
                    ann, opened

                let lookingUp () =
                    let asked = ref 0

                    site.Store.Finding <-
                        fun _ -> async {
                            if Interlocked.Increment asked = 2 then
                                raise why
                        }

                let removing () = site.Store.Removing <- raises
                // Identify stores that the session was used, and that is let through.
                let puttingIn () =
                    site.Store.Putting <-
                        fun record -> async {
                            if record.Subject = Some(subjectOf "ben") then
                                raise why
                        }

                let puttingOut () =
                    site.Store.Putting <-
                        fun record -> async {
                            if record.Revoked then
                                raise why
                        }

                for target, fail in
                    [
                        "/sign-in/ben", lookingUp
                        "/sign-in/ben", removing
                        "/sign-out", lookingUp
                        "/sign-out", puttingOut
                    ] do
                    failing target fail |> fst |> isOf site "ann"

                // The library removes the old session before it stores the new one.
                let ann, opened = failing "/sign-in/ben" puttingIn
                isNoMore site ann
                sweep site
                isClosed "at the next sweep" opened)

        testCase "where a sign-in is not to be had, the request is a failure and nothing ends" (fun () ->
            let invalid (sessions: Sessions<string>) = [
                publicRow "/nobody" (fun _ _ -> async {
                    do! sessions.SignIn { Issuer = ""; Id = "" } test
                    return whole [] ""
                })
            ]

            for target, says, setup in
                [
                    "/sign-in/ben",
                    "`SignIn`",
                    {
                        setup with
                            Options = fun options -> { options with SignIn = None }
                    }
                    "/nobody", "Subject", { setup with Rows = invalid }
                ] do
                use site = new Site(setup)
                // The site cannot sign her in either.
                let ann = SessionAdapter.mintSessionId ()
                site.Store.Put(SessionRecord.issue ann (Some(subjectOf "ann")) test absoluteLimit idleLimit 0L)
                let ann = SessionId.value ann
                let opened = opens site [ cookie ann ]
                let came = ask site "POST" target [ cookie ann ]
                Expect.equal (came.Status, setCookies came) (500, []) "a failure, and the cookie stays"
                Expect.stringContains (next "failure" site.Handed.Failures).Message says "the application is told why"
                isOf site "ann" ann
                isOpen "and its stream is open" opened
                Expect.equal (ask site "POST" "/sign-out" [ cookie ann ]).Status 200 "a sign-out is to be had"
                isClosed "signed out" opened)

        testCase "a request that fails after somebody was signed in sets the new cookie all the same" (fun () ->
            let why = InvalidOperationException "failed"

            let rows (sessions: Sessions<string>) = [
                publicRow "/fails" (fun _ _ -> async {
                    do! sessions.SignIn (subjectOf "ben") test
                    return raise why
                })
            ]

            let replaced = {
                setup with
                    Options =
                        fun options -> {
                            options with
                                OnSessionReplaced = Some(fun _ -> raise why)
                        }
            }

            for target, setup in [ "/fails", { setup with Rows = rows }; "/sign-in/ben", replaced ] do
                use site = new Site(setup)
                let old = site.SignIn "ann"
                let came = ask site "POST" target [ cookie old ]
                Expect.equal came.Status 500 "a failure"
                Expect.equal (next "failure" site.Handed.Failures) why "the application is told"
                sessionIn (setCookies came) |> isOf site "ben"
                isNoMore site old)

        testCase "a row whose time is over while it signs somebody in leaves no session that no browser has" (fun () ->
            use site = new Site(setup)
            let old = site.SignIn "ann"
            let begun = new BlockingCollection<string>()

            let released =
                TaskCompletionSource TaskCreationOptions.RunContinuationsAsynchronously

            site.Store.Putting <-
                fun record -> async {
                    if record.Id <> SessionId old && not record.Revoked then
                        begun.Add(SessionId.value record.Id)
                        do! Async.AwaitTask released.Task
                }

            use connection = new Wire.Connection(site.Port)
            connection.Send(request "POST" "/sign-in/ben" [ cookie old ])
            let session = next "session" begun
            site.RowClock.Advance rowTime
            let came = (connection.Read()).Value
            Expect.equal (came.Status, setCookies came) (503, []) "the time is over, and the cookie stays"
            released.SetResult()

            until "the session that no browser has is ended" (fun () ->
                match site.Store.Record session with
                | Some record -> record.Revoked
                | None -> false)

            isNoMore site session
            isNoMore site old)

        testCase "a row whose time is over after it signed somebody in sets the new cookie" (fun () ->
            let signedIn = new BlockingCollection<unit>()

            let rows (sessions: Sessions<string>) = [
                publicRow "/slow" (fun _ _ -> async {
                    do! sessions.SignIn (subjectOf "ben") test
                    signedIn.Add(())
                    do! Async.Sleep Int32.MaxValue
                    return whole [] ""
                })
            ]

            use site = new Site({ setup with Rows = rows })
            use connection = new Wire.Connection(site.Port)
            connection.Send(request "POST" "/slow" [])
            next "sign-in" signedIn
            site.RowClock.Advance rowTime
            let came = (connection.Read()).Value
            Expect.equal came.Status 503 "the time is over"
            sessionIn (setCookies came) |> isOf site "ben")

        testCase "once its response has begun, a request signs nobody in, and its sign-out ends the session" (fun () ->
            let raised = new BlockingCollection<exn>()
            use goOn = new SemaphoreSlim(0)

            let rows (sessions: Sessions<string>) = [
                publicRow "/late" (fun _ _ ->
                    async.Return {
                        Status = 200
                        Headers = []
                        Body =
                            ResponseBody.Pushed(fun send -> async {
                                match! Async.Catch(sessions.SignIn (subjectOf "ben") test) with
                                | Choice1Of2() -> ()
                                | Choice2Of2 why -> raised.Add why

                                let! _ = send (Served.bytesOf "one")
                                do! goOn.WaitAsync() |> Async.AwaitTask
                                do! sessions.SignOut()
                                let! _ = send (Served.bytesOf "two")
                                ()
                            })
                    })
            ]

            use site = new Site({ setup with Rows = rows })
            let ann = site.SignIn "ann"
            use connection = new Wire.Connection(site.Port)
            connection.Send(request "GET" "/late" [ cookie ann ])
            let status, headers = connection.ReadHead().Value
            Expect.equal (status, Wire.contentsOf "Set-Cookie" headers) (200, []) "no cookie"
            Expect.equal (connection.ReadChunk()) (Some "one") "it goes on"
            Expect.stringContains (next "failure" raised).Message "has begun" "the sign-in says why"
            isOf site "ann" ann
            goOn.Release() |> ignore
            Expect.equal (connection.ReadChunk()) None "the sign-out cuts its own stream off"
            let came = ask site "GET" "/private" [ cookie ann ]
            Expect.equal (came.Status, setCookies came) (401, [ cleared ]) "the next response clears the cookie")
    ]
