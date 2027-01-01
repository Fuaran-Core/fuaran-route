// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// An application whose callers are read from sessions: its store, its clocks, its table and its streams, each in the
/// hands of the test.
module Fuaran.Route.Identity.Tests.Site

open System
open System.Collections.Concurrent
open System.Net.Http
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

/// The sessions of a test, in memory, with what the test wants to happen before each act on them.
[<Sealed>]
type Store() =
    let inner = MemoryStore.createSessions ()

    member val Finding: SessionId -> Async<unit> = (fun _ -> async.Return()) with get, set
    member val Putting: SessionRecord -> Async<unit> = (fun _ -> async.Return()) with get, set
    member val Removing: SessionId -> Async<unit> = (fun _ -> async.Return()) with get, set

    member this.Witness: SessionStore = {
        inner with
            Find =
                fun id -> async {
                    do! this.Finding id
                    return! inner.Find id
                }
            Put =
                fun id record -> async {
                    do! this.Putting record
                    do! inner.Put id record
                }
            Remove =
                fun id -> async {
                    do! this.Removing id
                    do! inner.Remove id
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
    Rows: Sessions<string> -> SiteRow list
    /// What is changed of the identity library's options.
    Options: Fuaran.Identity.AspNetCore.AdapterOptions -> Fuaran.Identity.AspNetCore.AdapterOptions
    /// What becomes of the function that fills the identify stage.
    Identify: (RequestHead -> Async<Identity<string>>) -> RequestHead -> Async<Identity<string>>
    /// What the adapter is given in the place of the register of the sessions.
    Streams: StreamRegister<string> -> StreamRegister<string>
}

let setup: Setup = {
    Protocols = HttpProtocols.Http1
    Rows = fun _ -> []
    Options = id
    Identify = id
    Streams = id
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

let cacheable = {
    Field = "Cache-Control"
    Content = "public, max-age=60"
}

let subjectOf (name: string) : Subject = {
    Issuer = "https://issuer.example"
    Id = name
}

/// A site that runs. Its rows are `/public` and `/private`, which answer who the caller is; `/open`, which opens a
/// stream for anyone; `/sign-in/{name}` and `/sign-out`; `/sign-in/{name}/open` and `/sign-out/open`, which open a stream
/// after that; and those of the setup.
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

    let signIn (name: string) (context: HttpContext) =
        SessionAdapter.signIn (subjectOf name) (SessionMethod.Custom "test") context
        |> Async.AwaitTask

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

    /// A cache may keep it, as far as the handler says.
    let done': Handler = fun _ _ -> async { return whole [ cacheable ] "" }

    let signingIn (sessions: Sessions<string>) (answer: Handler) : Handler =
        fun admission body -> async {
            do!
                sessions.SignIn
                    (subjectOf (List.exactlyOne admission.Matched.Captures).Value)
                    (SessionMethod.Custom "test")

            return! answer admission body
        }

    let signingOut (sessions: Sessions<string>) (answer: Handler) : Handler =
        fun admission body -> async {
            do! sessions.SignOut()
            return! answer admission body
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
                    (optionsWith (setup.Streams sessions.Streams))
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
                        publicRow "/sign-in/{name:identifier}" (signingIn sessions done')
                        publicRow "/sign-in/{name:identifier}/open" (signingIn sessions opening)
                        publicRow "/sign-out" (signingOut sessions done')
                        publicRow "/sign-out/open" (signingOut sessions opening)
                        yield! setup.Rows sessions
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

/// Move the clock of the sweeps by the time between two, and wait until the sweep that began is done.
let sweep (site: Site) : unit =
    site.UntilSweepIsDue()
    site.SweepClock.Advance sweepEvery
    site.UntilSweepIsDue()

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

/// Ask over HTTP/2 with this session, and answer once the head of the response has come.
let askOverHttp2 (client: HttpClient) (site: Site) (method: HttpMethod) (target: string) (session: string) =
    Hosting.askOverHttp2 client site.Port method target (cookie session)

/// The line that clears the cookie: its name, its path and its attributes are those it was set with.
let cleared =
    $"{cookieName}=; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/; secure; samesite=lax; httponly"

let cacheControl (came: Wire.Came) : string list =
    Wire.contentsOf "Cache-Control" came.Headers

let setCookies (came: Wire.Came) : string list =
    Wire.contentsOf "Set-Cookie" came.Headers

/// A stream that is open: the client that reads it, the header of its response, and the function that pushes it.
type Opened = {
    Client: Wire.Connection
    Headers: HeaderField list
    Stream: Stream
}

/// Ask for a stream at this target, and answer once it is open.
let opensAt (site: Site) (target: string) (headers: (string * string) list) : Opened =
    let connection = new Wire.Connection(site.Port)
    connection.Send(request "GET" target headers)
    let status, came = connection.ReadHead().Value
    Expect.equal status 200 "the stream is opened"

    {
        Client = connection
        Headers = came
        Stream = next "stream" site.Opened
    }

let opens (site: Site) (headers: (string * string) list) : Opened = opensAt site "/open" headers

let isOpen (what: string) (opened: Opened) : unit =
    Expect.isTrue (opened.Stream.Push "piece") what
    Expect.equal (opened.Client.ReadChunk()) (Some "piece") what

/// It was cut off, and a piece that is pushed after that reaches nobody.
let isClosed (what: string) (opened: Opened) : unit =
    Expect.equal (opened.Client.ReadChunk()) None what
    Expect.isFalse (opened.Stream.Push "late") what
    Expect.isTrue (opened.Client.HasEnded()) what
