// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// An application on Kestrel, on a port the system gives, with a table mounted; and what it was handed and logged.
module Fuaran.Route.AspNetCore.Tests.Hosting

open System
open System.Collections.Concurrent
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Threading.Tasks
open Expecto
open Fuaran.Route
open Fuaran.Route.AspNetCore
open Fuaran.Route.Tests
open Fuaran.Route.AspNetCore.Tests.OverSocket
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Server.Kestrel.Core
open Microsoft.Extensions.Logging

/// Take the next of what is handed over, waited for. The time only fails a run in which it never comes.
let next (what: string) (handed: BlockingCollection<'item>) : 'item =
    let mutable item = Unchecked.defaultof<'item>

    if handed.TryTake(&item, 120000) then
        item
    else
        failtestf "no %s came" what

(* ---- the server ---- *)

type Logged = {
    Level: LogLevel
    Text: string
    Raised: exn
}

/// A sink for everything the application logs.
let private sink (logged: ConcurrentQueue<Logged>) : ILoggerProvider =
    let logger =
        { new ILogger with
            member _.BeginScope _ = null
            member _.IsEnabled _ = true

            member _.Log(level, _, state, raised, format) =
                logged.Enqueue {
                    Level = level
                    Text = format.Invoke(state, raised)
                    Raised = raised
                }
        }

    { new ILoggerProvider with
        member _.CreateLogger _ = logger
        member _.Dispose() = ()
    }

[<Sealed>]
type Application(app: WebApplication, logged: ConcurrentQueue<Logged>) =
    let port = (app.Urls |> Seq.exactlyOne |> Uri).Port
    member _.Port = port

    /// What was logged as an error, by the server or by anything else.
    member _.Errors =
        logged |> Seq.filter (fun line -> line.Level >= LogLevel.Error) |> List.ofSeq

    interface Running with
        member _.Port = port

        member _.Dispose() =
            app.StopAsync().GetAwaiter().GetResult()

/// Build an application that listens on this machine alone, over this protocol, and let `pipeline` make what it runs.
let build
    (protocols: HttpProtocols)
    (configure: WebApplicationBuilder -> unit)
    (pipeline: WebApplication -> unit)
    : WebApplication * ConcurrentQueue<Logged> =
    let logged = ConcurrentQueue()
    let builder = WebApplication.CreateSlimBuilder()

    builder.Logging.ClearProviders().AddProvider(sink logged).SetMinimumLevel LogLevel.Debug
    |> ignore

    builder.WebHost.ConfigureKestrel(fun server ->
        server.Listen(IPAddress.Loopback, 0, (fun listen -> listen.Protocols <- protocols)))
    |> ignore

    configure builder
    let app = builder.Build()
    pipeline app
    app, logged

let startWith (protocols: HttpProtocols) configure pipeline : Application =
    let app, logged = build protocols configure pipeline
    app.StartAsync().GetAwaiter().GetResult()
    new Application(app, logged)

(* ---- the table, and what the application supplies ---- *)

/// Room for what a test sends, and small enough that a test can pass it.
let private headerLimit: HeaderLimit = { Fields = 20u; Characters = 1000u }

let rules: HeadRules = {
    Hosts = [ "app.example" ]
    Headers = {
        Api = headerLimit
        Page = headerLimit
        Asset = headerLimit
        Inbound = headerLimit
    }
    DevelopmentBuild = false
}

/// The user a request names in a header. `bad` is a credential that is not good.
let private identify (head: RequestHead) =
    match Wire.contentsOf "X-User" head.Headers with
    | [ "bad" ] -> Identity.Refused
    | [ user ] -> Identity.Identified user
    | _ -> Identity.Anonymous

/// What an application was handed.
[<Sealed>]
type Handed() =
    member val Records = new BlockingCollection<ServeRecord<string>>()
    member val Failures = new BlockingCollection<exn>()

let hostOf (handed: Handed) : ServeHost<string, string, string> = {
    Rules = rules
    Stages = {
        Identify = fun head -> async.Return(identify head)
        IsCrossSite = fun _ -> async.Return false
        Narrow = fun _ _ -> async.Return ""
        Admit = fun _ _ _ -> async.Return Admittance.Admitted
        IsWithinFloodLimit = fun _ _ _ _ -> async.Return true
    }
    AskApproval = fun _ -> async.Return Served.askedForApproval
    Record = fun record -> async { handed.Records.Add record }
    Failed = fun why -> async { handed.Failures.Add why }
    Time = TimeProvider.System
}

/// A row that anyone may call, and what serves it.
type Route = {
    Path: string
    BodyBytes: uint64
    Handler: RowHandler<string, string, string>
}

let route (path: string) (handler: RowHandler<string, string, string>) : Route = {
    Path = path
    BodyBytes = 0UL
    Handler = handler
}

/// A row that answers this.
let answering (path: string) (response: Response) : Route =
    route path (fun _ _ -> async.Return response)

let tableOf (routes: Route list) : ServedSurface<string, string, string> =
    let kindOf (route: Route) =
        Kind.Raw {
            Methods = set [ Method.Get; Method.Head; Method.Post ]
            Pattern = Result.defaultWith (failtestf "%s: %A" route.Path) (Pattern.read route.Path)
        }

    let surface: Surface<string> = {
        Rows = [
            for route in routes ->
                {
                    Kind = kindOf route
                    Requirement = Requirement.Public "a test calls it"
                    Limits = {
                        BodyBytes = route.BodyBytes
                        Flood = None
                        TimeMilliseconds = 120000u
                    }
                    Exposure = {
                        SchemaVersions = []
                        DevelopmentOnly = false
                    }
                }
        ]
        ReservedPrefixes = []
    }

    match Surface.validate RawRows.Allowed surface with
    | Error refusals -> failtestf "the table is not valid: %A" refusals
    | Ok valid ->
        [
            for route in routes -> RowBinding.create HandlerForm.Raw (kindOf route) route.Handler
        ]
        |> ServedSurface.bind valid
        |> Result.defaultWith (failtestf "the bindings do not fit: %A")

(* ---- the adapter ---- *)

let optionsWith (streams: StreamRegister<string>) : AdapterOptions<string> = {
    Posture = Posture.Development
    Limits = ServerLimits.standard
    Streams = streams
}

/// A stream is closed by the name of its user.
let byUser (memory: StreamMemory) : StreamRegister<string> = memory.KeyedBy(fun _ user -> user)

let options () : AdapterOptions<string> = optionsWith (byUser (StreamMemory 16))

/// An application over HTTP/1.1 with nothing in it but the table.
let mounted
    (options: AdapterOptions<string>)
    (host: ServeHost<string, string, string>)
    (served: ServedSurface<string, string, string>)
    : Application =
    startWith HttpProtocols.Http1 ignore (Adapter.mount options host served)

/// A client of HTTP/2 without TLS, which keeps no cookies of its own and calls `connects` for each connection it makes.
let http2Client (connects: unit -> unit) : HttpClient =
    new HttpClient(
        new SocketsHttpHandler(
            UseCookies = false,
            ConnectCallback =
                fun context token ->
                    connects ()
                    let socket = new Socket(SocketType.Stream, ProtocolType.Tcp)

                    task {
                        do! socket.ConnectAsync(context.DnsEndPoint, token)
                        return new NetworkStream(socket, true) :> Stream
                    }
                    |> ValueTask<Stream>
        )
    )

/// Ask over HTTP/2 with one header line beside the host, and answer once the head of the response has come.
let askOverHttp2
    (client: HttpClient)
    (port: int)
    (method: HttpMethod)
    (target: string)
    (name: string, content: string)
    : HttpResponseMessage =
    use message = new HttpRequestMessage(method, $"http://127.0.0.1:{port}{target}")

    message.Version <- HttpVersion.Version20
    message.VersionPolicy <- HttpVersionPolicy.RequestVersionExact
    message.Headers.Host <- "app.example"
    message.Headers.Add(name, content)
    client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult()

let private hostLine = "Host", "app.example"

/// A request with a host that is declared.
let request (method: string) (target: string) (headers: (string * string) list) : string =
    Wire.requestOf method target (hostLine :: headers)

let get (target: string) : string = request "GET" target []

/// Read a body to its end, and answer how many bytes came.
let countBody (body: RequestBody) : Async<int64> =
    let rec next (count: int64) = async {
        match! body.Read() with
        | BodyRead.Piece piece -> return! next (count + int64 piece.Length)
        | BodyRead.End
        | BodyRead.Stopped -> return count
    }

    next 0L
