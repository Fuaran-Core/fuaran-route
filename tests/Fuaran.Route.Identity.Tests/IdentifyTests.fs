// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Test family `Sessions.Identify`: who a request is from, by the session it presents.
module Fuaran.Route.Identity.Tests.IdentifyTests

open System
open System.Threading
open System.Threading.Tasks
open Expecto
open Fuaran.Identity
open Fuaran.Route
open Fuaran.Route.AspNetCore.Tests
open Fuaran.Route.AspNetCore.Tests.Hosting
open Fuaran.Route.Identity.Tests.Site
open Microsoft.AspNetCore.Server.Kestrel.Core

/// Why a private row refused a request, as the library noted it.
let private refusalOf (site: Site) (headers: (string * string) list) : Reason option =
    Expect.equal (get site "/private" headers) (401, "") "a row that needs somebody refuses it"

    match (next "record" site.Handed.Records).Outcome with
    | ServeOutcome.Refused refused -> Some refused.Reason
    | _ -> None

/// Each session that is not good, and why.
let private notGood (site: Site) : (string * string) list = [
    let ended change =
        let session = site.SignIn "ann"
        site.Store.Put(change (site.Store.Record session).Value)
        session

    "unknown", "no-such-session"
    "malformed", "not!a!session"
    "empty", ""
    "revoked", ended (SessionRecord.revoke 0L)
    "expired", ended (fun record -> { record with ExpiresAt = 0L })
    "idle", ended (fun record -> { record with IdleLimit = 0L })
]

let tests =
    testList "Sessions.Identify" [
        testCase "a signed-in request is served as the principal the application makes of its subject" (fun () ->
            use site = new Site(setup)
            let ann, ben = site.SignIn "ann", site.SignIn "ben"

            for target in [ "/public"; "/private" ] do
                Expect.equal (get site target [ cookie ann ]) (200, "ann") "the one"
                Expect.equal (get site target [ cookie ben ]) (200, "ben") "the other")

        testCase "no session and a visitor's session are anonymous" (fun () ->
            use site = new Site(setup)

            for headers in [ []; [ "Cookie", "another=1" ]; [ cookie (site.Visit()) ] ] do
                Expect.equal (refusalOf site headers) (Some Reason.NotIdentified) "nobody is identified"
                Expect.equal (get site "/public" headers) (200, "nobody") "a public row serves it"
                next "record" site.Handed.Records |> ignore)

        testCase
            "a session that has ended, is not known or cannot be read is refused, and anonymous on a public row"
            (fun () ->
                use site = new Site(setup)

                for what, session in notGood site do
                    Expect.equal (refusalOf site [ cookie session ]) (Some Reason.CredentialRefused) what
                    Expect.equal (get site "/public" [ cookie session ]) (200, "nobody") what
                    next "record" site.Handed.Records |> ignore)

        testCase
            "a store that raises makes the request a failure, and the application is told what it raised"
            (fun () ->
                use site = new Site(setup)
                let ann = site.SignIn "ann"
                let why = InvalidOperationException "the store is down"
                site.Store.Finding <- fun _ -> async { return raise why }

                for target in [ "/public"; "/private" ] do
                    Expect.equal (get site target [ cookie ann ]) (500, "") "a failure on every row"

                    Expect.equal
                        (next "failure" site.Handed.Failures)
                        why
                        "what was raised, and not what it was wrapped in")

        testCase "of two cookies of the session's name the last counts, in one line or in two" (fun () ->
            use site = new Site(setup)
            let ann, ben = site.SignIn "ann", site.SignIn "ben"

            let both first second =
                $"{cookieName}={first}; other=1; {cookieName}={second}"

            Expect.equal (get site "/private" [ "Cookie", both ann ben ]) (200, "ben") "one line"
            Expect.equal (get site "/private" [ "Cookie", both ben ann ]) (200, "ann") "one line, the other way"
            Expect.equal (get site "/private" [ cookie ann; cookie ben ]) (200, "ben") "two lines"
            Expect.equal (get site "/private" [ cookie ben; cookie ann ]) (200, "ann") "two lines, the other way")

        testCase "over HTTP/2 a session is read from a cookie line that is sent in parts" (fun () ->
            use site =
                new Site(
                    {
                        setup with
                            Protocols = HttpProtocols.Http2
                    }
                )

            let ann = site.SignIn "ann"

            let fields = [
                yield! Http2Wire.getOf "/private"
                "cookie", "before=1"
                "cookie", $"{cookieName}={ann}"
                "cookie", "after=1"
            ]

            Expect.equal (Http2Wire.send site.Port fields) Http2Wire.Became.Answered "it is answered"
            Expect.equal (next "record" site.Handed.Records).Outcome ServeOutcome.Answered "as somebody's request")

        testCase "an Authorization line is not read" (fun () ->
            use site = new Site(setup)
            let bearer = "Authorization", "Bearer abc"
            Expect.equal (refusalOf site [ bearer ]) (Some Reason.NotIdentified) "with no cookie it is nobody's"
            Expect.equal (get site "/private" [ bearer; cookie (site.SignIn "ann") ]) (200, "ann") "the cookie counts")

        testCase "a session that is read too late is not given to the next request on the connection" (fun () ->
            use found = new SemaphoreSlim(0)

            use site =
                new Site(
                    {
                        setup with
                            Identify =
                                fun identify head -> async {
                                    try
                                        return! identify head
                                    finally
                                        found.Release() |> ignore
                                }
                    }
                )

            let ann, ben = site.SignIn "ann", site.SignIn "ben"

            for late, nextOne, target, name in
                [
                    ann, ben, "/private", "ben"
                    ann, site.Visit(), "/public", "nobody"
                    "no-such-session", ben, "/private", "ben"
                    "no-such-session", site.Visit(), "/public", "nobody"
                ] do
                use asked = new SemaphoreSlim(0)

                let released =
                    TaskCompletionSource TaskCreationOptions.RunContinuationsAsynchronously

                site.Store.Finding <-
                    fun session -> async {
                        if session = SessionId late then
                            asked.Release() |> ignore
                            do! Async.AwaitTask released.Task
                    }

                use connection = new Wire.Connection(site.Port)
                connection.Send(request "GET" "/private" [ cookie late ])
                Expect.isTrue (asked.Wait 120000) "the store is asked"
                site.RowClock.Advance rowTime
                Expect.equal (connection.Read() |> Option.map _.Status) (Some 503) "the row's time is over"

                // The store answers, and identify ends, when the next request is here and before its table is asked.
                site.InFront <-
                    fun _ -> async {
                        released.TrySetResult() |> ignore
                        do! found.WaitAsync() |> Async.AwaitTask
                    }

                connection.Send(request "GET" target [ cookie nextOne ])
                let came = connection.Read().Value
                Expect.equal (came.Status, came.Body) (200, name) "the next caller is served as themselves"
                Expect.isEmpty (setCookies came) "and keeps their cookie"
                Expect.isTrue (found.Wait 120000) "the second identify has ended"
                site.InFront <- fun _ -> async.Return())
    ]
