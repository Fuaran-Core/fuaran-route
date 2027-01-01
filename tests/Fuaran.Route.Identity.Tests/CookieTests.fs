// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Test family `Sessions.Cookie`: when the cookie of a session is cleared on the way out.
module Fuaran.Route.Identity.Tests.CookieTests

open System.Net.Http
open Expecto
open Fuaran.Route
open Fuaran.Route.AspNetCore.Tests
open Fuaran.Route.AspNetCore.Tests.Hosting
open Fuaran.Route.Identity.Tests.Site
open Microsoft.AspNetCore.Server.Kestrel.Core

/// The line that clears the cookie: its name, its path and its attributes are those it was set with.
let private cleared =
    $"{cookieName}=; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/; secure; samesite=lax; httponly"

let private cacheable = {
    Field = "Cache-Control"
    Content = "public, max-age=60"
}

let private cacheControl (came: Wire.Came) =
    Wire.contentsOf "Cache-Control" came.Headers

let private rows = [
    publicRow "/cacheable" (fun _ _ -> async.Return(whole [ cacheable ] "page"))
    publicRow "/raises" (fun _ _ -> async { return failwith "the handler failed" })
]

let tests =
    testList "Sessions.Cookie" [
        testCase
            "the cookie of a session that is not good is cleared on a public row, on a refusal, on a failure and on a stream"
            (fun () ->
                use site = new Site({ setup with Rows = rows })
                let ended = site.SignIn "ann"
                site.Revoke ended

                for session in [ ended; "no-such-session"; "not!a!session" ] do
                    for method, target, status in
                        [
                            "GET", "/public", 200
                            "HEAD", "/public", 200
                            "GET", "/cacheable", 200
                            "GET", "/private", 401
                            "GET", "/raises", 500
                        ] do
                        let came = ask site method target [ cookie session ]
                        Expect.equal came.Status status target
                        Expect.equal (setCookies came) [ cleared ] target
                        Expect.equal (cacheControl came) [ "no-store" ] "and no cache may keep the response"

                use connection = new Wire.Connection(site.Port)
                connection.Send(request "GET" "/open" [ cookie ended ])
                let _, headers = connection.ReadHead().Value
                Expect.equal (Wire.contentsOf "Set-Cookie" headers) [ cleared ] "a stream")

        testCase "over HTTP/2 the cookie is cleared too" (fun () ->
            use site =
                new Site(
                    {
                        setup with
                            Protocols = HttpProtocols.Http2
                    }
                )

            use client = http2Client ignore

            for target, status in [ "/public", 200; "/private", 401 ] do
                use came = askOverHttp2 client site HttpMethod.Get target "no-such-session"
                Expect.equal (int came.StatusCode) status target
                Expect.equal (List.ofSeq (came.Headers.GetValues "Set-Cookie")) [ cleared ] target)

        testCase
            "nothing is cleared for a good session, a visitor's or none, and a cache may keep the response"
            (fun () ->
                use site = new Site({ setup with Rows = rows })

                for headers in [ [ cookie (site.SignIn "ann") ]; [ cookie (site.Visit()) ]; [] ] do
                    for target in [ "/public"; "/private"; "/raises" ] do
                        Expect.isEmpty (setCookies (ask site "GET" target headers)) target

                    let came = ask site "GET" "/cacheable" headers
                    Expect.isEmpty (setCookies came) "a page that may be kept"
                    Expect.equal (cacheControl came) [ cacheable.Content ] "as its handler said")

        testCase "nothing is cleared where the store raised" (fun () ->
            use site = new Site(setup)
            let ann = site.SignIn "ann"
            site.Store.Finding <- fun _ -> async { return failwith "the store is down" }

            for target in [ "/public"; "/private" ] do
                let came = ask site "GET" target [ cookie ann ]
                Expect.equal came.Status 500 "a failure"
                Expect.isEmpty (setCookies came) "the session may be good"

            site.Store.Finding <- fun _ -> async.Return()
            Expect.equal (get site "/private" [ cookie ann ]) (200, "ann") "and it is")

        testCase "a response that sets or clears the cookie itself is left as it is" (fun () ->
            use site = new Site(setup)

            match setCookies (ask site "POST" "/sign-in/ann" [ cookie "no-such-session" ]) with
            | [ line ] ->
                let session = line.Split(';').[0].Substring(cookieName.Length + 1)

                Expect.equal
                    (get site "/private" [ cookie session ])
                    (200, "ann")
                    "the new session is the one that is set"
            | lines -> failtestf "one line sets the cookie, and there were %A" lines

            Expect.equal
                (setCookies (ask site "POST" "/sign-out" [ cookie "no-such-session" ]))
                [ cleared ]
                "a sign-out clears it once")

        testCase "a cookie of another name does not pass for the session's" (fun () ->
            let others = [
                $"{cookieName}-2=1"
                $"x={cookieName}=1"
                cookieName.ToUpperInvariant() + "=1"
            ]

            let row =
                publicRow "/others" (fun _ _ ->
                    async.Return(whole [ for line in others -> { Field = "Set-Cookie"; Content = line } ] ""))

            use site = new Site({ setup with Rows = [ row ] })

            Expect.equal
                (setCookies (ask site "GET" "/others" [ cookie "no-such-session" ]))
                (others @ [ cleared ])
                "the handler's lines stay, and the session's cookie is cleared")
    ]
