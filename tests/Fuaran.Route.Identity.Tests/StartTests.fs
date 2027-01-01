// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Test family `Sessions.Start`: what stops an application from starting, and that there is no second table.
module Fuaran.Route.Identity.Tests.StartTests

open System
open System.Threading
open Expecto
open Fuaran.Identity
open Fuaran.Identity.AspNetCore
open Fuaran.Route
open Fuaran.Route.AspNetCore
open Fuaran.Route.AspNetCore.Tests
open Fuaran.Route.AspNetCore.Tests.Hosting
open Fuaran.Route.Identity
open Fuaran.Route.Identity.Tests.Site
open Fuaran.Route.Tests
open Microsoft.AspNetCore.Server.Kestrel.Core
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.DependencyInjection.Extensions

let private options = {
    AdapterConfig.defaults with
        Store = Some(MemoryStore.createSessions ())
}

let private settings: SessionSettings<string> = {
    Identity = options
    Principal = _.Id
    SweepEvery = sweepEvery
    Failed = fun _ -> async.Return()
    Time = TimeProvider.System
}

/// Start an application with these services, and answer why it does not start.
let private refusal (configure: IServiceCollection -> unit) : string =
    let app, _ =
        build HttpProtocols.Http1 (fun builder -> configure builder.Services) ignore

    try
        app.StartAsync().GetAwaiter().GetResult()
        app.StopAsync().GetAwaiter().GetResult()
        failtest "the application started"
    with :? InvalidOperationException as why ->
        why.Message

let tests =
    testList "Sessions.Start" [
        testCase "the path rules of the identity options have no effect, and the row's requirement decides" (fun () ->
            use site =
                new Site(
                    {
                        setup with
                            Options =
                                fun options -> {
                                    options with
                                        Paths = [
                                            PathRule.requireSignedIn "/public"
                                            PathRule.allowAnonymous "/private"
                                        ]
                                        FormProtectedPaths = [ "/public" ]
                                }
                    }
                )

            let visitor = [ cookie (site.Visit()) ]

            for headers in [ []; visitor ] do
                for method in [ "GET"; "POST" ] do
                    Expect.equal (ask site method "/public" headers).Status 200 "a public row serves anyone"
                    let came = ask site method "/private" headers
                    Expect.equal came.Status 401 "a row that needs somebody refuses nobody's request"
                    Expect.isEmpty (setCookies came) "and no visitor's session is begun"

            Expect.equal (get site "/private" [ cookie (site.SignIn "ann") ]) (200, "ann") "it serves somebody")

        testCase "an application whose sessions are registered twice, or not at all, does not start" (fun () ->
            let add (services: IServiceCollection) =
                Sessions.add settings services |> ignore

            for times, configure in
                [
                    2, (fun services -> [ add; add ] |> List.iter (fun add -> add services))
                    2,
                    (fun services ->
                        add services

                        services.AddFuaranIdentitySessions { options with CookieName = "another" }
                        |> ignore)
                    2,
                    (fun services ->
                        services.AddFuaranIdentitySessions { options with CookieName = "another" }
                        |> ignore

                        add services)
                    0,
                    (fun services ->
                        add services
                        services.RemoveAll<ConnectionRegister>() |> ignore)
                ] do
                Expect.stringContains (refusal configure) $"are registered {times} times" "it says so")

        testCase "options that the identity library refuses stop the start" (fun () ->
            let invalid = {
                settings with
                    Identity = { options with IdleLimit = 0L }
            }

            Expect.stringContains
                (refusal (fun services -> Sessions.add invalid services |> ignore))
                "IdleLimit"
                "the library names what is wrong")

        testCase "options with no store, and a wait that no timer can wait, are refused" (fun () ->
            let add settings () =
                Sessions.add settings (ServiceCollection()) |> ignore

            Expect.throwsT<ArgumentException>
                (add {
                    settings with
                        Identity = { options with Store = None }
                })
                "no store"

            let waits = [
                TimeSpan.Zero
                TimeSpan.FromTicks -1L
                Timeout.InfiniteTimeSpan
                TimeSpan.FromMilliseconds 4294967295.
                TimeSpan.MaxValue
            ]

            for wait in waits do
                Expect.throwsT<ArgumentOutOfRangeException> (add { settings with SweepEvery = wait }) (string wait)

            for wait in [ TimeSpan.FromTicks 1L; TimeSpan.FromMilliseconds 4294967294. ] do
                add { settings with SweepEvery = wait } ())

        testCase "outside a request of its application, the stages raise" (fun () ->
            let sessions = Sessions.add settings (ServiceCollection())

            let head: RequestHead = {
                Method = "GET"
                Target = "/"
                Headers = []
                UnannouncedBody = false
            }

            let raises what (work: unit -> unit) =
                Expect.throwsT<InvalidOperationException> work what

            raises "identify" (fun () -> Served.within (sessions.Identify head) |> ignore)
            raises "the register" (fun () -> Served.within (sessions.Streams.Begin head) |> ignore)
            raises "a sign-in" (fun () -> Served.within (sessions.SignIn (subjectOf "ann") SessionMethod.Oidc))
            raises "a sign-out" (fun () -> Served.within (sessions.SignOut())))

        testCase
            "sessions whose streams are registered elsewhere identify nobody, and the application is told"
            (fun () ->
                // With the register and its key apart, a host that gave the one and left the other out served on, and a sign-out
                // left the streams of its session open.
                for other in [ byUser (StreamMemory 16); StreamRegister.closedByNothing ] do
                    use site = new Site({ setup with Streams = fun _ -> other })
                    let came = ask site "GET" "/public" [ cookie (site.SignIn "ann") ]
                    Expect.equal (came.Status, setCookies came) (500, []) "no request is served"

                    Expect.stringContains
                        (next "failure" site.Handed.Failures).Message
                        "`Streams`"
                        "it says what is missing")
    ]
