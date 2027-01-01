// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// An application whose callers are read from sessions: its store, its clocks, its table and its streams, each in the
/// hands of the test.
module Fuaran.Route.Identity.Tests.Site

open System
open System.Collections.Concurrent
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Expecto
open Fuaran.Identity
open Fuaran.Identity.AspNetCore
open Fuaran.Route
open Fuaran.Route.AspNetCore
open Fuaran.Route.Identity
open Fuaran.Route.Testing
open Fuaran.Route.Tests
open Fuaran.Route.AspNetCore.Tests
open Fuaran.Route.AspNetCore.Tests.Hosting
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Server.Kestrel.Core
open Microsoft.Extensions.Primitives

/// Wait for something that no event tells of. The time only fails a run in which it never holds.
let until (what: string) (holds: unit -> bool) : unit =
    if not (SpinWait.SpinUntil(holds, 120000)) then
        failtestf "never: %s" what

/// The sessions of a test, in memory, with what the test wants to happen before each look-up.
[<Sealed>]
type Store() =
    let inner = MemoryStore.createSessions ()

    member val Finding: SessionId -> Async<unit> = (fun _ -> async.Return()) with get, set

    member this.Witness: SessionStore = {
        inner with
            Find =
                fun id -> async {
                    do! this.Finding id
                    return! inner.Find id
                }
    }

    member _.Put(record: SessionRecord) =
        Served.within (inner.Put record.Id record)

    member _.Record(session: string) =
        Served.within (inner.Find(SessionId session))

/// An open stream, seen from the function that pushes it.
[<Sealed>]
type Stream(caller: string) =
    let pieces = Channel.CreateUnbounded<string>()
    let answers = new BlockingCollection<bool>()

    /// The principal the stream was opened for, or `nobody`.
    member _.Caller = caller

    /// Push a piece, and answer what the push answered.
    member _.Push(piece: string) : bool =
        Expect.isTrue (pieces.Writer.TryWrite piece) "the piece is handed over"
        next "answer to a push" answers

    /// End it, where its client has not gone.
    member _.End() = pieces.Writer.TryComplete() |> ignore

    /// Push what it is handed, until it is ended or a push answers that the client has gone.
    member _.Run(send: ReadOnlyMemory<byte> -> Async<bool>) : Async<unit> =
        let rec next () = async {
            let! isMore = pieces.Reader.WaitToReadAsync().AsTask() |> Async.AwaitTask

            if isMore then
                let! piece = pieces.Reader.ReadAsync().AsTask() |> Async.AwaitTask
                let! isThere = send (Served.bytesOf piece)
                answers.Add isThere

                if isThere then
                    return! next ()
        }

        next ()

type Handler = RowHandler<string, string, string>

/// A row of a test. Nobody is refused by what it requires but who is not signed in.
type SiteRow = {
    Methods: Set<Method>
    Path: string
    IsPublic: bool
    Handler: Handler
}

let publicRow path handler = {
    Methods = set [ Method.Get; Method.Head; Method.Post ]
    Path = path
    IsPublic = true
    Handler = handler
}

let privateRow path handler = {
    publicRow path handler with
        IsPublic = false
}

let callerOf (admission: Admission<string, string, string>) : string =
    match admission.Caller with
    | Caller.Anonymous -> "nobody"
    | Caller.Identified(name, _) -> name

let whole (headers: HeaderField list) (text: string) : Response = {
    Status = 200
    Headers = headers
    Body = ResponseBody.Whole(Served.bytesOf text)
}

/// Answers who its caller is.
let who: Handler = fun admission _ -> async { return whole [] (callerOf admission) }

/// The time of every row, and the time between two sweeps.
let rowTime = TimeSpan.FromSeconds 10.
let sweepEvery = TimeSpan.FromSeconds 60.

/// What the sessions of a site last, in milliseconds.
let idleLimit = 1_000L
let absoluteLimit = 10_000L

let cookieName = "the-session"

/// What a test says of its site.
type Setup = {
    Protocols: HttpProtocols
    Rows: SiteRow list
    /// What is changed of the identity library's options.
    Options: Fuaran.Identity.AspNetCore.AdapterOptions -> Fuaran.Identity.AspNetCore.AdapterOptions
    /// What becomes of the function that fills the identify stage.
    Identify: (RequestHead -> Async<Identity<string>>) -> RequestHead -> Async<Identity<string>>
}

let setup: Setup = {
    Protocols = HttpProtocols.Http1
    Rows = []
    Options = id
    Identify = id
}

let private tableOf (rows: SiteRow list) : ServedSurface<string, string, string> =
    let kindOf row =
        Kind.Raw {
            Methods = row.Methods
            Pattern = Result.defaultWith (failtestf "%s: %A" row.Path) (Pattern.read row.Path)
        }

    let surface: Surface<string> = {
        Rows = [
            for row in rows ->
                {
                    Kind = kindOf row
                    Requirement =
                        if row.IsPublic then
                            Requirement.Public "a test calls it"
                        else
                            Requirement.Required "somebody"
                    Limits = {
                        BodyBytes = 0UL
                        Flood = None
                        TimeMilliseconds = uint32 rowTime.TotalMilliseconds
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
            for row in rows -> RowBinding.create HandlerForm.Raw (kindOf row) row.Handler
        ]
        |> ServedSurface.bind valid
        |> Result.defaultWith (failtestf "the bindings do not fit: %A")

/// A site that runs. Its rows are `/public` and `/private`, which answer who the caller is; `/open`, which opens a
/// stream for anyone; `/sign-in/{name}` and `/sign-out`; and those of the setup.
[<Sealed>]
type Site(setup: Setup) =
    let store = Store()
    let handed = Handed()
    let opened = new BlockingCollection<Stream>()
    let streams = ConcurrentBag<Stream>()
    let rowClock = ManualTime()
    let sweepClock = ManualTime()
    let connections = ConnectionRegister.create ()
    let sweepFailures = new BlockingCollection<exn>()
    let mutable now = 0L
    let mutable services: IServiceProvider = null
    let mutable inFront: HttpContext -> Async<unit> = fun _ -> async.Return()

    /// A context for the identity library to read a cookie from and to write one to. It is no request's.
    let contextOf (cookies: string list) =
        let context = DefaultHttpContext(RequestServices = services)
        context.Request.Headers.Cookie <- StringValues(Array.ofList cookies)
        context

    let contextOfHead (head: RequestHead) =
        contextOf (Wire.contentsOf "Cookie" head.Headers)

    /// The lines that set or clear a cookie in the answer of the identity library.
    let cookiesOf (context: HttpContext) = [
        for line in context.Response.Headers.SetCookie -> { Field = "Set-Cookie"; Content = line }
    ]

    let signIn (name: string) (context: HttpContext) =
        SessionAdapter.signIn
            {
                Issuer = "https://issuer.example"
                Id = name
            }
            (SessionMethod.Custom "test")
            context
        |> Async.AwaitTask

    let signingIn: Handler =
        fun admission _ -> async {
            let context = contextOfHead admission.Matched.Request
            let! _ = signIn (List.exactlyOne admission.Matched.Captures).Value context
            return whole (cookiesOf context) ""
        }

    let signingOut: Handler =
        fun admission _ -> async {
            let context = contextOfHead admission.Matched.Request
            do! SessionAdapter.signOut context |> Async.AwaitTask
            return whole (cookiesOf context) ""
        }

    let opening: Handler =
        fun admission _ -> async {
            return {
                Status = 200
                Headers = []
                Body =
                    ResponseBody.Pushed(fun send ->
                        let stream = Stream(callerOf admission)
                        streams.Add stream
                        opened.Add stream
                        stream.Run send)
            }
        }

    let app, _ =
        let mutable sessions = Unchecked.defaultof<Sessions<string>>

        build
            setup.Protocols
            (fun builder ->
                sessions <-
                    builder.Services
                    |> Sessions.add {
                        Identity =
                            setup.Options {
                                AdapterConfig.defaults with
                                    Store = Some store.Witness
                                    SignIn =
                                        Some {
                                            Issuer = "https://issuer.example"
                                            CallbackPath = "/sign-in"
                                        }
                                    CookieName = cookieName
                                    IdleLimit = idleLimit
                                    AbsoluteLimit = absoluteLimit
                                    Clock = fun () -> Volatile.Read &now
                                    Connections = Some connections
                            }
                        Principal = _.Id
                        SweepEvery = sweepEvery
                        Failed = fun why -> async { sweepFailures.Add why }
                        Time = sweepClock
                    })
            (fun app ->
                app.Use(fun (context: HttpContext) (rest: RequestDelegate) ->
                    task {
                        do! inFront context
                        do! rest.Invoke context
                    }
                    :> Task)
                |> ignore

                let host = hostOf handed

                Adapter.mount
                    {
                        optionsWith sessions.Streams with
                            StreamKey = sessions.StreamKey
                    }
                    {
                        host with
                            Time = rowClock
                            Stages = {
                                host.Stages with
                                    Identify = setup.Identify sessions.Identify
                            }
                    }
                    (tableOf [
                        publicRow "/public" who
                        privateRow "/private" who
                        publicRow "/open" opening
                        publicRow "/sign-in/{name:identifier}" signingIn
                        publicRow "/sign-out" signingOut
                        yield! setup.Rows
                    ])
                    app)

    do services <- app.Services
    do app.StartAsync().GetAwaiter().GetResult()
    let port = (app.Urls |> Seq.exactlyOne |> Uri).Port

    member _.Port = port
    member _.Services = services
    member _.Store = store
    member _.Handed = handed
    member _.Opened = opened
    member _.RowClock = rowClock
    member _.SweepClock = sweepClock
    member _.SweepFailures = sweepFailures
    /// The open streams the identity library knows of.
    member _.Connections = connections

    /// What the clock of the sessions says, in milliseconds.
    member _.Now
        with get () = Volatile.Read &now
        and set (value: int64) = Volatile.Write(&now, value)

    /// What happens to each request before the table sees it.
    member _.InFront
        with set (value: HttpContext -> Async<unit>) = inFront <- value

    /// Sign somebody in on a browser of their own, and answer the session.
    member _.SignIn(name: string) : string =
        signIn name (contextOf []) |> Served.within |> SessionId.value

    /// Sign somebody in on the browser that has this session, which ends with that.
    member _.SignInOver(session: string, name: string) : unit =
        signIn name (contextOf [ $"{cookieName}={session}" ]) |> Served.within |> ignore

    /// Begin a visitor's session, and answer it.
    member _.Visit() : string =
        let session = SessionAdapter.mintSessionId ()
        store.Put(SessionRecord.issueAnonymous session absoluteLimit idleLimit 0L)
        SessionId.value session

    member _.Revoke(session: string) : unit =
        SessionAdapter.revokeSessionByIdAsync 0L (SessionId session) services
        |> Async.AwaitTask
        |> Served.within
        |> ignore

    /// Wait until the application waits for its next sweep.
    member _.UntilSweepIsDue() =
        until "the next sweep is waited for" (fun () -> sweepClock.Waiting = 1)

    /// End every stream and stop. A server that stops waits for what is open.
    member _.Stop() =
        for stream in streams do
            stream.End()

        app.StopAsync().GetAwaiter().GetResult()

    interface IDisposable with
        member this.Dispose() = this.Stop()

/// The header line that presents a session.
let cookie (session: string) : string * string = "Cookie", $"{cookieName}={session}"

/// Send one request on a connection of its own, and read what comes back.
let ask (site: Site) (method: string) (target: string) (headers: (string * string) list) : Wire.Came =
    use connection = new Wire.Connection(site.Port)
    connection.Send(request method target headers)

    connection.ReadTo method
    |> Option.defaultWith (fun () -> failtestf "%s %s was answered nothing" method target)

/// The status and the body of a GET.
let get (site: Site) (target: string) (headers: (string * string) list) : int * string =
    let came = ask site "GET" target headers
    came.Status, came.Body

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
                        return new NetworkStream(socket, true) :> System.IO.Stream
                    }
                    |> ValueTask<System.IO.Stream>
        )
    )

/// Ask over HTTP/2 with this session, and answer once the head of the response has come.
let askOverHttp2 (client: HttpClient) (site: Site) (method: HttpMethod) (target: string) (session: string) =
    use message =
        new HttpRequestMessage(method, $"http://127.0.0.1:{site.Port}{target}")

    message.Version <- HttpVersion.Version20
    message.VersionPolicy <- HttpVersionPolicy.RequestVersionExact
    message.Headers.Host <- "app.example"
    message.Headers.Add("Cookie", $"{cookieName}={session}")
    client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult()

let setCookies (came: Wire.Came) : string list =
    Wire.contentsOf "Set-Cookie" came.Headers
