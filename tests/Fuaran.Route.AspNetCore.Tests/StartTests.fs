// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// Test family `Adapter.Start`: what stops an application from starting, and the limits it starts with.
module Fuaran.Route.AspNetCore.Tests.StartTests

open System
open System.IO
open System.Net
open System.Text.Json
open System.Threading.Tasks
open Expecto
open Fuaran.Route
open Fuaran.Route.AspNetCore
open Fuaran.Route.Tests
open Fuaran.Route.AspNetCore.Tests.Hosting
open Fuaran.Route.AspNetCore.Tests.Wire
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Hosting.Server
open Microsoft.AspNetCore.Server.Kestrel.Core
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Options

/// The test framework has a case of this name.
type private Version = System.Version

/// A server that is not Kestrel.
type private OtherServer() =
    interface IServer with
        member _.Features = null
        member _.StartAsync(_, _) = Task.CompletedTask
        member _.StopAsync _ = Task.CompletedTask
        member _.Dispose() = ()

let private table = tableOf [ answering "/a" (Served.answerOf 200 "a") ]

let private configureProxies (configure: ForwardedHeadersOptions -> unit) (builder: WebApplicationBuilder) =
    builder.Services.Configure<ForwardedHeadersOptions> configure |> ignore

let private behindProxy =
    configureProxies (fun proxies -> proxies.KnownIPNetworks.Add(IPNetwork.Parse "10.1.0.0/16"))

/// Build an application and mount the table on it, and answer the faults it was refused for.
let private faultsOf
    (configure: WebApplicationBuilder -> unit)
    (options: AdapterOptions<string>)
    (rules: HeadRules)
    : StartFault list =
    try
        build HttpProtocols.Http1 configure (Adapter.mount options { hostOf (Handed()) with Rules = rules } table)
        |> ignore

        []
    with :? StartRefusedException as refused ->
        refused.Faults

let private production = {
    options () with
        Posture = Posture.Production
}

let private withLimits (limits: ServerLimits) = { options () with Limits = limits }

/// The rules, with a class of row that allows more than the others.
let private withInbound (limit: HeaderLimit) = {
    rules with
        Headers = { rules.Headers with Inbound = limit }
}

let private surroundings (versions: (string * Version) list) : Surroundings =
    let app, _ = build HttpProtocols.Http1 behindProxy ignore

    {
        Surroundings.ofApplication app with
            Versions = versions
    }

let tests =
    testList "Adapter.Start" [
        testCase "an application in production does not start until a trusted proxy is named" (fun () ->
            let clear (proxies: ForwardedHeadersOptions) =
                proxies.KnownIPNetworks.Clear()
                proxies.KnownProxies.Clear()

            for named, configure in
                [
                    "nothing is set", ignore
                    "no entry is left, so that every peer is trusted", configureProxies clear
                    "the framework's own entry is set again",
                    configureProxies (fun proxies ->
                        clear proxies
                        proxies.KnownProxies.Add IPAddress.IPv6Loopback)
                ] do
                Expect.equal (faultsOf configure production rules) [ StartFault.NoTrustedProxy ] named

            for named, configure in
                [
                    "a range of addresses", behindProxy
                    "one address",
                    configureProxies (fun proxies -> proxies.KnownProxies.Add(IPAddress.Parse "10.1.2.3"))
                ] do
                Expect.isEmpty (faultsOf configure production rules) named)

        testCase "in development the trusted proxies are not looked at, and a warning says so" (fun () ->
            let _, logged =
                build HttpProtocols.Http1 ignore (Adapter.mount (options ()) (hostOf (Handed())) table)

            let warnings =
                logged |> Seq.filter (fun line -> line.Level = LogLevel.Warning) |> List.ofSeq

            Expect.hasLength warnings 1 "one warning"
            Expect.stringContains warnings.Head.Text "The posture is development" "that says which posture it is"

            let _, logged =
                build HttpProtocols.Http1 behindProxy (Adapter.mount production (hostOf (Handed())) table)

            Expect.isFalse (logged |> Seq.exists (fun line -> line.Level = LogLevel.Warning)) "production has none")

        testCase "a runtime or a framework below the floor is refused, whichever it is" (fun () ->
            let faultsWith versions =
                Start.faults (surroundings versions) Posture.Production ServerLimits.standard rules

            for running in [ "10.0.15"; "10.0.0"; "9.0.99"; "0.0" ] do
                for part in [ ".NET"; "ASP.NET Core" ] do
                    let versions = [
                        for each in [ ".NET"; "ASP.NET Core" ] ->
                            each, (if each = part then Version running else Start.floor)
                    ]

                    Expect.equal
                        (faultsWith versions)
                        [ StartFault.BelowFloor(part, Version running, Version(10, 0, 16)) ]
                        $"{part} {running}"

            for running in [ "10.0.16"; "10.0.17"; "10.1.0"; "11.0.0" ] do
                Expect.isEmpty (faultsWith [ ".NET", Version running; "ASP.NET Core", Version running ]) running)

        testCase "the versions that are looked at are those that run" (fun () ->
            let app, _ = build HttpProtocols.Http1 ignore ignore
            let versions = Map (Surroundings.ofApplication app).Versions
            Expect.equal versions.[".NET"] Environment.Version "the runtime"
            // The folder the framework was loaded from is named by its version.
            let folder = Path.GetDirectoryName typeof<KestrelServer>.Assembly.Location
            Expect.equal versions.["ASP.NET Core"] (Version(Path.GetFileName folder)) "the framework")

        testCase "a server that is not Kestrel is refused" (fun () ->
            let configure (builder: WebApplicationBuilder) =
                builder.Services.AddSingleton<IServer>(new OtherServer()) |> ignore

            Expect.equal
                (faultsOf configure (options ()) rules)
                [ StartFault.NotKestrel typeof<OtherServer>.FullName ]
                "no other server is known to hand over the target as it was received")

        testCase "limits below what the head rules allow are refused" (fun () ->
            let standard = ServerLimits.standard

            for limits, expected in
                [
                    { standard with HeaderLines = 20 }, []
                    { standard with HeaderLines = 19 }, [ StartFault.TooFewHeaderLines(19, 20L) ]
                    { standard with HeaderBytes = 3032 }, []
                    { standard with HeaderBytes = 3031 }, [ StartFault.TooFewHeaderBytes(3031, 3032L) ]
                ] do
                Expect.equal (faultsOf ignore (withLimits limits) rules) expected $"%A{limits}"

            // One class of row that allows more is enough.
            let inbound: HeaderLimit = {
                Fields = UInt32.MaxValue
                Characters = UInt32.MaxValue
            }

            Expect.equal
                (faultsOf ignore (options ()) (withInbound inbound))
                [
                    StartFault.TooFewHeaderLines(100, int64 UInt32.MaxValue)
                    StartFault.TooFewHeaderBytes(32768, 3L * int64 UInt32.MaxValue + 32L)
                ]
                "the largest limit there is")

        testCase "every fault is told at once, each with what to set" (fun () ->
            let configure (builder: WebApplicationBuilder) =
                builder.Services.AddSingleton<IServer>(new OtherServer()) |> ignore

            let limits = {
                HeaderLines = 0
                HeaderBytes = -1
                RequestLineBytes = 0
                KeepAlive = TimeSpan.Zero
                RequestHeaders = TimeSpan.FromSeconds -1.
            }

            let build () =
                build
                    HttpProtocols.Http1
                    configure
                    (Adapter.mount { production with Limits = limits } (hostOf (Handed())) table)

            let refused =
                try
                    build () |> ignore
                    failtest "it started"
                with :? StartRefusedException as refused ->
                    refused

            Expect.equal
                refused.Faults
                [
                    StartFault.NotKestrel typeof<OtherServer>.FullName
                    StartFault.NoTrustedProxy
                    StartFault.LimitNotPositive "HeaderLines"
                    StartFault.LimitNotPositive "HeaderBytes"
                    StartFault.LimitNotPositive "RequestLineBytes"
                    StartFault.LimitNotPositive "KeepAlive"
                    StartFault.LimitNotPositive "RequestHeaders"
                ]
                "every fault"

            for fault in refused.Faults do
                Expect.stringContains refused.Message (string fault) "the message has each")

        testCase "the limits hold on the server, over what the application set" (fun () ->
            let handed = Handed()
            let mutable set = null

            let limits = {
                ServerLimits.standard with
                    HeaderLines = 20
                    HeaderBytes = 4000
                    RequestLineBytes = 100
            }

            use running =
                startWith
                    HttpProtocols.Http1
                    (fun builder ->
                        builder.WebHost.ConfigureKestrel(fun server ->
                            server.Limits.MaxRequestHeaderCount <- 1000
                            server.Limits.MaxRequestLineSize <- 100000)
                        |> ignore)
                    (fun app ->
                        Adapter.mount (withLimits limits) (hostOf handed) table app
                        set <- app.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value.Limits)

            Expect.equal
                (set.KeepAliveTimeout, set.RequestHeadersTimeout)
                (TimeSpan.FromSeconds 130., TimeSpan.FromSeconds 30.)
                "the times"

            Expect.equal
                (set.Http2.MaxRequestHeaderFieldSize, set.Http3.MaxRequestHeaderFieldSize)
                (4000, 4000)
                "a line can take all the bytes there are for lines"

            let lines (count: int) (content: string) = [ for i in 1..count -> $"X-{i}", content ]

            for request, status in
                [
                    request "GET" "/a" (lines 19 "1"), 200
                    request "GET" "/a" (lines 20 "1"), 431
                    request "GET" "/a" (lines 4 (String('a', 900))), 200
                    request "GET" "/a" (lines 5 (String('a', 900))), 431
                    get ("/a?" + String('a', 80)), 200
                    get ("/a?" + String('a', 100)), 414
                ] do
                Expect.equal
                    (exchange running.Port request |> Option.map _.Status)
                    (Some status)
                    (request.Substring(0, 9))

            Expect.equal handed.Records.Count 3 "a request the server refuses does not reach the library")

        testCase "a connection that sends no request, or half of one, is ended" (fun () ->
            let limits = {
                ServerLimits.standard with
                    KeepAlive = TimeSpan.FromSeconds 1.
                    RequestHeaders = TimeSpan.FromSeconds 1.
            }

            use running = mounted (withLimits limits) (hostOf (Handed())) table

            for sent in [ ""; "GET /a HTTP/1.1\r\n" ] do
                use connection = new Connection(running.Port)
                connection.Send sent
                connection.Read() |> ignore
                Expect.isTrue (connection.HasEnded()) "the server does not wait for ever")

        testCase "the core package takes no web server on" (fun () ->
            let references =
                typeof<RequestHead>.Assembly.GetReferencedAssemblies() |> Array.map _.Name

            Expect.isEmpty (references |> Array.filter _.StartsWith("Microsoft.")) "nothing of the framework"

            use declared =
                JsonDocument.Parse(File.ReadAllText(Path.Combine(Corpus.repoRoot, "gates/package-dependencies.json")))

            let rowOf (id: string) =
                declared.RootElement.GetProperty("packages").EnumerateArray()
                |> Seq.find (fun row -> row.GetProperty("id").GetString() = id)

            let dependenciesOf (id: string) = [
                for each in (rowOf id).GetProperty("dependencies").EnumerateArray() -> each.GetString()
            ]

            Expect.equal (dependenciesOf "Fuaran.Route") [ "FSharp.Core" ] "the core package has one dependency"

            Expect.equal
                (dependenciesOf "Fuaran.Route.AspNetCore")
                [ "FSharp.Core"; "Fuaran.Route" ]
                "and the adapter has the core beside it")
    ]
