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
    /// How long to wait between two sweeps. A sweep closes the streams of every session that has expired, or that another
    /// process ended, and counts each other session with an open stream as used. Keep it well below the idle limit: a
    /// session that is only watched is idle to a request that comes later than that after the last sweep.
    SweepEvery: TimeSpan
    /// Handed what a sweep raised. It is not waited for, and what it raises is dropped. The next sweep runs all the same.
    Failed: exn -> Async<unit>
    /// What the wait between two sweeps goes by: `TimeProvider.System`, except where a test tells the time.
    Time: TimeProvider
}

/// The stages and the register that an application's sessions fill. **All three belong together:** with another register, or
/// with another key, a session that ends leaves its streams open.
type Sessions<'principal> = {
    /// For `Stages.Identify`. A signed-in session is its principal's. A visitor's session, and no session, is anonymous. A
    /// session that has ended, that is not known or that cannot be read is refused, and its cookie is then cleared.
    Identify: RequestHead -> Async<Identity<'principal>>
    /// For `AdapterOptions.Streams`. It is the register of the identity library, so whatever ends a session there closes
    /// its streams here.
    Streams: StreamRegister
    /// For `AdapterOptions.StreamKey`: the identifier of the session, where somebody is signed in. **It is the session's
    /// credential**, so it belongs in no log.
    StreamKey: RequestHead -> 'principal option -> string option
}

/// The sessions of `Fuaran.Identity` for a table on Kestrel.
[<RequireQualifiedAccess>]
module Sessions =

    /// What the session of a request was found to be.
    [<RequireQualifiedAccess>]
    type private Found =
        /// Nobody asked yet, or there is nobody signed in and nothing to clear.
        | Nothing
        | SignedIn of session: string
        | NotGood

    /// One request: the application it came to, and what was found of it. Identify can still run when its request has been
    /// answered, and then writes to a value that nobody reads.
    [<Sealed>]
    type private Asked(services: IServiceProvider) =
        member _.Services = services
        member val Found = Found.Nothing with get, set

    /// Wait for a task. It hands over what it raised inside another exception, which says nothing.
    let private finished (work: Task<'answer>) : Async<'answer> = async {
        try
            return! Async.AwaitTask work
        with :? AggregateException as many when many.InnerExceptions.Count = 1 ->
            return raise many.InnerException
    }

    /// Ask the identity library about the session a request presents. **It is asked with a context made for the question**,
    /// and never with that of the request: the library keeps its answer in the context, and the server gives the context of
    /// a request that has been answered to the next one on the connection.
    let private ask (principalOf: Subject -> 'principal) (asked: Asked) (head: RequestHead) = async {
        let context = DefaultHttpContext(RequestServices = asked.Services)

        context.Request.Headers.Cookie <-
            StringValues [|
                for header in head.Headers do
                    if String.Equals(header.Field, "Cookie", StringComparison.OrdinalIgnoreCase) then
                        header.Content
            |]

        match! finished (SessionAdapter.decideAsync context) with
        | Decision.Admitted subject ->
            let principal = principalOf subject

            let session, _ =
                SessionAdapter.tryConnectionPrincipal context
                |> Option.bind SessionAdapter.trySplitConnectionPrincipal
                |> Option.get

            asked.Found <- Found.SignedIn(SessionId.value session)
            return Identity.Identified principal
        | Decision.Anonymous _
        | Decision.Refused Refusal.NonePresented -> return Identity.Anonymous
        | Decision.Refused _ ->
            asked.Found <- Found.NotGood
            return Identity.Refused
    }

    /// Register a stream under its session, and then look the session up. It can have ended since the caller was identified:
    /// before the stream was on the register, where nothing closed it.
    let private register
        (connections: ConnectionRegister)
        (clock: unit -> int64)
        (asked: Asked)
        (stream: OpeningStream)
        : Async<StreamRegistration> =
        async {
            match stream.Key with
            | None -> return StreamRegistration.Registered ignore
            | Some key ->
                let entry = connections.Register(SessionId key, stream.Close)

                let! stands =
                    async { return! finished (SessionAdapter.canPushAsync (clock ()) (SessionId key) asked.Services) }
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

    /// Clear the session's cookie, as the identity library clears it, unless this response sets it. A cache that several
    /// people share must not keep such a response, since it would clear the cookie of each of them.
    let private clearCookie (name: string) (response: HttpResponse) : unit =
        let isSet =
            response.Headers.SetCookie
            |> Seq.exists (fun line -> line.Split('=').[0].Trim() = name)

        if not isSet then
            response.Cookies.Delete(name, SessionAdapter.cookieOptions ())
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
                            let asked = Asked services
                            current.Value <- Some asked

                            context.Response.OnStarting(fun () ->
                                match asked.Found with
                                | Found.NotGood -> clearCookie cookie context.Response
                                | Found.Nothing
                                | Found.SignedIn _ -> ()

                                Task.CompletedTask)

                            do! rest.Invoke context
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
            Identify = fun head -> async { return! ask settings.Principal (asked ()) head }
            Streams = {
                // The session is looked up, so nothing goes by how many closes there have been.
                ClosesSoFar = fun () -> 0L
                Register =
                    fun stream -> async { return! register connections settings.Identity.Clock (asked ()) stream }
                Close = fun key -> async { connections.CloseSession(SessionId key) |> ignore }
            }
            StreamKey =
                fun _ principal ->
                    match principal, asked().Found with
                    | Some _, Found.SignedIn session -> Some session
                    | _ -> None
        }
