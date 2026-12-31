// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.Route.AspNetCore

open System
open System.Threading
open System.Threading.Tasks
open Fuaran.Route
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Http.Features
open Microsoft.AspNetCore.Server.Kestrel.Core
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Options

/// What an application chooses of the adapter. Nothing here has a default.
type AdapterOptions<'principal> = {
    Posture: Posture
    /// The limits the server is given: `ServerLimits.standard`, or others.
    Limits: ServerLimits
    /// Where each pushed response is registered while it is open.
    Streams: StreamRegister
    /// The key a pushed response is registered under, from the request and the principal its `Identify` answered, or none.
    /// It decides nothing about access: the request has been admitted.
    StreamKey: RequestHead -> 'principal option -> string option
}

/// Fuaran.Route on Kestrel.
[<RequireQualifiedAccess>]
module Adapter =

    /// What is noted of a request when its caller is identified.
    [<Struct>]
    type private Noted<'principal> = {
        ClosesBefore: int64
        Principal: 'principal option
    }

    /// Give the application something that failed. It is not waited for, and what it raises is dropped.
    let private tell (host: ServeHost<'principal, 'scope, 'requirement>) (why: exn) : unit =
        Async.Start(
            async {
                try
                    do! host.Failed why
                with _ ->
                    ()
            }
        )

    /// Register a pushed response, run it, and take it off the register. A refused one is closed before it is begun, so
    /// nothing of it is written and its function is not run. It raises where registering raised, and nothing has then been
    /// written either.
    let private push
        (options: AdapterOptions<'principal>)
        (fails: exn -> unit)
        (context: HttpContext)
        (lifetime: IHttpRequestLifetimeFeature)
        (key: string option)
        (closesBefore: int64)
        (body: (ReadOnlyMemory<byte> -> Async<bool>) -> Async<unit>)
        : Task =
        task {
            let stream = PushedStream lifetime

            let! registration =
                options.Streams.Register {
                    Key = key
                    ClosesBefore = closesBefore
                    Close = stream.Close
                }
                |> Async.StartAsTask

            let takeOff =
                match registration with
                | StreamRegistration.Registered takeOff -> takeOff
                | StreamRegistration.Refused ->
                    stream.Close()
                    ignore

            try
                do! Outgoing.pushed context stream body
            with why ->
                fails why
                stream.Close()

            stream.End()

            try
                takeOff ()
            with why ->
                fails why
        }

    /// Write what a request was answered. Where that cannot be begun, the request is answered as a failure.
    let private write
        (fails: exn -> unit)
        (response: HttpResponse)
        (lifetime: IHttpRequestLifetimeFeature)
        (method: string)
        (openStream: ((ReadOnlyMemory<byte> -> Async<bool>) -> Async<unit>) -> Task)
        (answer: Response)
        : Task =
        task {
            let mutable undo = ignore

            try
                undo <- Outgoing.start response answer

                match answer.Body with
                | ResponseBody.Whole bytes -> do! Outgoing.whole response method bytes
                | ResponseBody.Pushed body when Outgoing.hasBody method answer.Status -> do! openStream body
                | ResponseBody.Pushed _ -> ()
            with
            | _ when lifetime.RequestAborted.IsCancellationRequested -> ()
            | why when not response.HasStarted ->
                fails why
                undo ()
                response.ContentLength <- Nullable()
                let failed = Response.ofTold Told.Failed
                Outgoing.start response failed |> ignore
                do! Outgoing.whole response method ReadOnlyMemory.Empty
        }

    let private serve
        (options: AdapterOptions<'principal>)
        (host: ServeHost<'principal, 'scope, 'requirement>)
        (served: ServedSurface<'principal, 'scope, 'requirement>)
        (context: HttpContext)
        : Task =
        task {
            let lifetime = context.Features.GetRequiredFeature<IHttpRequestLifetimeFeature>()
            let head = Incoming.head context
            let body = Incoming.Body(context, lifetime)
            let noted = ref { ClosesBefore = 0L; Principal = None }

            // The library counts the body against the row's limit, which can be above the server's own.
            let bodySize = context.Features.Get<IHttpMaxRequestBodySizeFeature>()

            if not (isNull bodySize || bodySize.IsReadOnly) then
                bodySize.MaxRequestBodySize <- Nullable()

            let identify request = async {
                let closesBefore = options.Streams.ClosesSoFar()
                let! identity = host.Stages.Identify request

                noted.Value <- {
                    ClosesBefore = closesBefore
                    Principal =
                        match identity with
                        | Identity.Identified principal -> Some principal
                        | Identity.Anonymous
                        | Identity.Refused -> None
                }

                return identity
            }

            let noting = {
                host with
                    Stages = { host.Stages with Identify = identify }
            }

            let! answer = task {
                try
                    let! response =
                        Async.StartAsTask(
                            Serve.request noting served {
                                Head = head
                                ReadPiece = body.ReadPiece
                            },
                            cancellationToken = lifetime.RequestAborted
                        )

                    return Some response
                with :? OperationCanceledException ->
                    return None
            }

            match answer with
            | None ->
                // Nothing was answered, and a server left to itself would write an empty success.
                lifetime.Abort()
            | Some response ->
                let openStream push' =
                    let key = options.StreamKey head noted.Value.Principal
                    push options (tell host) context lifetime key noted.Value.ClosesBefore push'

                do! write (tell host) context.Response lifetime head.Method openStream response

            do! body.Settled()
        }

    /// Give the server the limits. They hold for every connection, whatever else set them.
    let private setLimits (limits: ServerLimits) (server: KestrelServerLimits) : unit =
        server.MaxRequestHeaderCount <- limits.HeaderLines
        server.MaxRequestHeadersTotalSize <- limits.HeaderBytes
        server.Http2.MaxRequestHeaderFieldSize <- limits.HeaderBytes
        server.Http3.MaxRequestHeaderFieldSize <- limits.HeaderBytes
        server.MaxRequestLineSize <- limits.RequestLineBytes
        server.KeepAliveTimeout <- limits.KeepAlive
        server.RequestHeadersTimeout <- limits.RequestHeaders

    /// Mount a table on the application. It raises `StartRefusedException`, with every fault, where the application must
    /// not start.
    ///
    /// **It is the end of the pipeline.** What is added after it never runs, and a request that no row answers is given
    /// the library's refusal.
    let mount
        (options: AdapterOptions<'principal>)
        (host: ServeHost<'principal, 'scope, 'requirement>)
        (served: ServedSurface<'principal, 'scope, 'requirement>)
        (app: IApplicationBuilder)
        : unit =
        match Start.faults (Surroundings.ofApplication app) options.Posture options.Limits host.Rules with
        | [] -> ()
        | faults -> raise (StartRefusedException faults)

        let services = app.ApplicationServices
        setLimits options.Limits (services.GetRequiredService<IOptions<KestrelServerOptions>>().Value.Limits)

        if options.Posture.IsDevelopment then
            services.GetRequiredService<ILoggerFactory>().CreateLogger("Fuaran.Route.AspNetCore").LogWarning
                "The posture is development: which peers may say who a request is from was not checked, and it may be any of them."

        app.Run(RequestDelegate(serve options host served))
