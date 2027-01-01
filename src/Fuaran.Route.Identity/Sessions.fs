// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.Route.Identity

open System
open System.Threading
open System.Threading.Tasks
open Fuaran.Route
open Fuaran.Route.AspNetCore
open Fuaran.Identity
open Fuaran.Identity.AspNetCore
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Primitives

/// What an application gives to have its callers read from their sessions. Nothing here has a default.
type SessionSettings<'principal> = {
    /// The options of `Fuaran.Identity.AspNetCore`, with a store. **They are stated here and nowhere else:** `Sessions.add`
    /// registers them, and an application that also calls `AddFuaranIdentitySessions` does not start. Their path rules have
    /// no effect, since the table says who may reach what.
    Identity: Fuaran.Identity.AspNetCore.AdapterOptions
    /// The application's principal for the subject of a session.
    Principal: Subject -> 'principal
    /// How long to wait between two sweeps. A sweep closes the streams of every session that has expired, and counts each
    /// other session with an open stream as used. Keep it well below the idle limit: a session that is only watched is idle
    /// to a request that comes later than that after the last sweep.
    SweepEvery: TimeSpan
    /// Handed what a sweep raised. It is not waited for, and what it raises is dropped. The next sweep runs all the same.
    Failed: exn -> Async<unit>
    /// What the wait between two sweeps goes by: `TimeProvider.System`, except where a test tells the time.
    Time: TimeProvider
}

/// What an application's sessions fill, and what its handlers call. **All of it but `Streams` raises where the adapter was not
/// given these `Streams`**, since a session that ends would then leave its streams open.
type Sessions<'principal> = {
    /// For `Stages.Identify`. A signed-in session is its principal's. A visitor's session, and no session, is anonymous. A
    /// session that has ended, that is not known or that cannot be read is refused, and its cookie is then cleared.
    Identify: RequestHead -> Async<Identity<'principal>>
    /// For `AdapterOptions.Streams`. The streams of somebody who is signed in are closed by whatever ends their session, and
    /// no others are.
    Streams: StreamRegister<'principal>
    /// For a handler: sign somebody in on the browser whose request is being served, once the application is sure who it is.
    /// The session the browser had ends. **The cookie of the new one goes into the response by itself**, so a handler adds no
    /// line for it. A stream that this request opens after that is the new session's.
    ///
    /// It raises where the response has begun, and where the options have no `SignIn`. Nobody is then signed in.
    SignIn: Subject -> SessionMethod -> Async<unit>
    /// For a handler: end the session of the request that is being served, if it has one, and close its streams. The response
    /// clears the cookie by itself, unless it has begun.
    SignOut: unit -> Async<unit>
}

/// The sessions of `Fuaran.Identity` for a table on Kestrel.
[<RequireQualifiedAccess>]
module Sessions =

    /// One request: the application it came to, whose session it has, and what becomes of its cookie. Identify and a handler can
    /// still run when their request has been answered, and then write to a value that nobody reads.
    [<Sealed>]
    type private Asked(services: IServiceProvider, cookie: string) =
        let gate = obj ()
        let mutable session: SessionId option = None
        let mutable cookies: string list option = None
        let mutable setCookies = StringValues.Empty
        let mutable hasBegun = false

        member _.Services = services

        /// The `Cookie` lines of the request, or what they are once a handler has signed somebody in or out.
        member _.Cookies =
            match cookies with
            | Some lines -> lines
            | None ->
                invalidOp
                    "The adapter was not given the `Streams` of these sessions, so a session that ends would leave its streams open. Give `AdapterOptions` the `Streams` too."

        member _.Session = session
        member _.HasBegun = lock gate (fun () -> hasBegun)
        member _.Begin(lines: string list) = cookies <- Some lines

        /// The session was looked up. What sets or clears its cookie goes into the response, if that has not begun.
        member _.Found(found: SessionId option, lines: StringValues) =
            lock gate (fun () ->
                if not hasBegun then
                    session <- found
                    setCookies <- lines)

        /// A handler changed the session. It answers whether the response can still say so.
        member _.Changed(changed: SessionId option, lines: StringValues) : bool =
            lock gate (fun () ->
                session <- changed

                if not hasBegun then
                    setCookies <- lines

                cookies <-
                    Some [
                        for session in Option.toList changed -> $"{cookie}={SessionId.value session}"
                    ]

                not hasBegun)

        /// The response begins, or there will be none. What it is given is what sets or clears the cookie.
        member _.Answer() : StringValues =
            lock gate (fun () ->
                hasBegun <- true
                setCookies)

    /// Wait for a task. It hands over what it raised inside another exception, which says nothing.
    let private finished (work: Task<'answer>) : Async<'answer> = async {
        try
            return! Async.AwaitTask work
        with :? AggregateException as many when many.InnerExceptions.Count = 1 ->
            return raise many.InnerException
    }

    let private cookiesOf (head: RequestHead) : string list = [
        for header in head.Headers do
            if String.Equals(header.Field, "Cookie", StringComparison.OrdinalIgnoreCase) then
                header.Content
    ]

    /// What the identity library is asked with: these `Cookie` lines, in **a context made for the question and never that of
    /// the request**. The library keeps its answer in the context, and the server gives the context of a request that has been
    /// answered to the next one on the connection.
    let private contextOf (asked: Asked) (cookies: string list) : HttpContext =
        let context = DefaultHttpContext(RequestServices = asked.Services)
        context.Request.Headers.Cookie <- StringValues(Array.ofList cookies)
        context

    /// Whose session the identity library left in a context.
    let private sessionOf (context: HttpContext) : SessionId option =
        SessionAdapter.tryConnectionPrincipal context
        |> Option.bind SessionAdapter.trySplitConnectionPrincipal
        |> Option.map fst

    /// Ask the identity library about the session a request presents.
    let private ask (principalOf: Subject -> 'principal) (cookie: string) (asked: Asked) (head: RequestHead) = async {
        let context = contextOf asked (cookiesOf head)

        match! finished (SessionAdapter.decideAsync context) with
        | Decision.Admitted subject ->
            let principal = principalOf subject
            asked.Found(sessionOf context, StringValues.Empty)
            return Identity.Identified principal
        | Decision.Anonymous _
        | Decision.Refused Refusal.NonePresented -> return Identity.Anonymous
        | Decision.Refused _ ->
            context.Response.Cookies.Delete(cookie, SessionAdapter.cookieOptions ())
            asked.Found(None, context.Response.Headers.SetCookie)
            return Identity.Refused
    }

    /// Run this to its end, also where the handler that waits for it is given up. The store is changed by then.
    let private toItsEnd (work: Async<'answer>) : Async<'answer> = async {
        return! finished (Async.StartAsTask(work, cancellationToken = CancellationToken.None))
    }

    /// Have the identity library change the session of the request. It answers the session whose cookie can no longer be sent,
    /// if there is one. Where the library raises after it set the cookie, the response sets that cookie all the same, since the
    /// store has its session.
    let private change (asked: Asked) (work: HttpContext -> Task) : Async<SessionId option> = async {
        let context = contextOf asked asked.Cookies
        let! outcome = async { do! finished (task { do! work context }) } |> Async.Catch
        let lines = context.Response.Headers.SetCookie

        let unsent =
            if lines.Count = 0 then
                None
            else
                let session = sessionOf context
                if asked.Changed(session, lines) then None else session

        match outcome with
        | Choice1Of2() -> return unsent
        | Choice2Of2 why -> return raise why
    }

    /// Register a stream under its session, and then look the session up. It can have ended since the caller was identified:
    /// before the stream was on the register, where nothing closed it.
    let private register
        (connections: ConnectionRegister)
        (clock: unit -> int64)
        (asked: Asked)
        (close: unit -> unit)
        : Async<StreamRegistration> =
        async {
            match asked.Session with
            | None -> return StreamRegistration.Registered ignore
            | Some session ->
                let entry = connections.Register(session, close)

                let! stands =
                    async { return! finished (SessionAdapter.canPushAsync (clock ()) session asked.Services) }
                    |> Async.Catch

                match stands with
                | Choice1Of2 true -> return StreamRegistration.Registered entry.Dispose
                | Choice1Of2 false ->
                    entry.Dispose()
                    return StreamRegistration.Refused
                | Choice2Of2 why ->
                    entry.Dispose()
                    return raise why
        }

    let private signIn
        (options: Fuaran.Identity.AspNetCore.AdapterOptions)
        (asked: Asked)
        (subject: Subject)
        (method: SessionMethod)
        : Async<unit> =
        async {
            if options.SignIn.IsNone then
                invalidOp "The options of Fuaran.Identity have no `SignIn`, so nobody can be signed in."

            if asked.HasBegun then
                invalidOp "The response has begun, so it cannot set the cookie of a session. Nobody was signed in."

            match! change asked (fun context -> SessionAdapter.signIn subject method context) with
            | Some session ->
                // No browser has it or will.
                let! _ = finished (SessionAdapter.revokeSessionByIdAsync (options.Clock()) session asked.Services)

                invalidOp
                    "The response began while somebody was signed in, and could not set the cookie. The session was ended."
            | None -> ()
        }

    /// Set or clear the session's cookie with these lines, unless this response sets it by itself. A cache that several people
    /// share must not keep such a response, since it would give each of them the cookie of one.
    let private setCookie (name: string) (response: HttpResponse) (lines: StringValues) : unit =
        let isSet =
            response.Headers.SetCookie
            |> Seq.exists (fun line -> line.Split('=').[0].Trim() = name)

        if lines.Count > 0 && not isSet then
            response.Headers.SetCookie <- StringValues.Concat(response.Headers.SetCookie, lines)
            response.Headers.CacheControl <- "no-store"

    /// Stands in front of all that the application runs, and refuses a start where the sessions are registered twice.
    let private inFront (current: AsyncLocal<Asked option>) (cookie: string) : IStartupFilter =
        { new IStartupFilter with
            member _.Configure next =
                Action<IApplicationBuilder>(fun app ->
                    let services = app.ApplicationServices
                    let registered = services.GetServices<ConnectionRegister>() |> Seq.length

                    if registered <> 1 then
                        invalidOp
                            $"The application does not start: the sessions of Fuaran.Identity are registered {registered} times. `Sessions.add` registers them. Call it once, and leave out `AddFuaranIdentitySessions`."

                    app.Use(fun (context: HttpContext) (rest: RequestDelegate) ->
                        task {
                            let asked = Asked(services, cookie)
                            current.Value <- Some asked

                            context.Response.OnStarting(fun () ->
                                setCookie cookie context.Response (asked.Answer())
                                Task.CompletedTask)

                            try
                                do! rest.Invoke context
                            finally
                                asked.Answer() |> ignore
                        }
                        :> Task)
                    |> ignore

                    next.Invoke app)
        }

    /// Sweeps until the application stops. The wait begins again once a sweep is done, so there is one at a time.
    [<Sealed>]
    type private Sweeps<'principal>(settings: SessionSettings<'principal>, services: IServiceProvider) =
        inherit BackgroundService()

        override _.ExecuteAsync stop = task {
            while true do
                do! Task.Delay(settings.SweepEvery, settings.Time, stop)

                try
                    do! SessionAdapter.sweepAsync (settings.Identity.Clock()) services
                with why ->
                    Async.Start(
                        async {
                            try
                                do! settings.Failed why
                            with _ ->
                                ()
                        }
                    )
        }

    /// The longest a timer waits.
    let private longestWait = TimeSpan.FromMilliseconds 4294967294.

    /// Register the sessions of an application, and answer what fills the table's identify stage and the adapter's register.
    /// The cookie of a session that is not good is then cleared, and the streams of one that has expired are closed, with
    /// nothing more to call.
    ///
    /// What it answers works for the requests of the application that is built from these services, and raises for any other.
    /// It raises where the options have no store, or where the time between two sweeps is not one a timer can wait.
    let add (settings: SessionSettings<'principal>) (services: IServiceCollection) : Sessions<'principal> =
        if settings.Identity.Store.IsNone then
            invalidArg
                (nameof settings)
                "The options of Fuaran.Identity have no `Store`. Without one no session is known, and every session's cookie would be cleared."

        if settings.SweepEvery <= TimeSpan.Zero || settings.SweepEvery > longestWait then
            raise (
                ArgumentOutOfRangeException(
                    nameof settings,
                    settings.SweepEvery,
                    "`SweepEvery` is not a time that a timer can wait."
                )
            )

        let current = AsyncLocal<Asked option>()

        let asked () =
            match current.Value with
            | None ->
                invalidOp
                    "This request did not come through the application whose services `Sessions.add` was given, so its session cannot be read."
            | Some asked -> asked

        let connections =
            settings.Identity.Connections |> Option.defaultWith ConnectionRegister.create

        SessionAdapter.add
            {
                settings.Identity with
                    Connections = Some connections
            }
            services
        |> ignore

        services
            .AddSingleton<IStartupFilter>(inFront current settings.Identity.CookieName)
            .AddHostedService(fun services -> new Sweeps<'principal>(settings, services))
        |> ignore

        {
            Identify =
                fun head -> async {
                    let asked = asked ()
                    asked.Cookies |> ignore
                    return! ask settings.Principal settings.Identity.CookieName asked head
                }
            Streams = {
                Begin =
                    fun head -> async {
                        let asked = asked ()
                        asked.Begin(cookiesOf head)
                        return fun stream -> register connections settings.Identity.Clock asked stream.Close
                    }
            }
            SignIn =
                fun subject method -> async { return! signIn settings.Identity (asked ()) subject method |> toItsEnd }
            SignOut =
                fun () -> async {
                    let! _ = change (asked ()) SessionAdapter.signOut |> toItsEnd
                    return ()
                }
        }
