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
    /// Where each pushed response is registered while it is open, and what closes it.
    Streams: StreamRegister<'principal>
}

/// Fuaran.Route on Kestrel.
[<RequireQualifiedAccess>]
module Adapter =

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
        (register: (unit -> unit) -> Async<StreamRegistration>)
        (fails: exn -> unit)
        (context: HttpContext)
        (lifetime: IHttpRequestLifetimeFeature)
        (body: (ReadOnlyMemory<byte> -> Async<bool>) -> Async<unit>)
        : Task =
        task {
            let stream = PushedStream lifetime

            let! registration = register stream.Close |> Async.StartAsTask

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
                undo <- Outgoing.start response method answer

                if Response.hasBody method answer.Status then
                    match answer.Body with
                    | ResponseBody.Pushed body -> do! openStream body
                    | ResponseBody.Whole bytes when bytes.IsEmpty -> ()
                    | ResponseBody.Whole bytes ->
                        let! _ = response.BodyWriter.WriteAsync bytes
                        ()
            with
            | _ when lifetime.RequestAborted.IsCancellationRequested -> ()
            | why when not response.HasStarted ->
                fails why
                undo ()
                Outgoing.start response method (Response.ofTold Told.Failed) |> ignore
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
            // What registers a stream of this request, once its caller has been identified. Nothing is pushed before that.
            let register =
                ref (fun (_: unit -> unit) -> async { return StreamRegistration.Refused })

            // The library counts the body against the row's limit, which can be above the server's own.
            let bodySize = context.Features.Get<IHttpMaxRequestBodySizeFeature>()

            if not (isNull bodySize || bodySize.IsReadOnly) then
                bodySize.MaxRequestBodySize <- Nullable()

            let identify request = async {
                let! registerFor = options.Streams.Begin head
                let! identity = host.Stages.Identify request

                let principal =
                    match identity with
                    | Identity.Identified principal -> Some principal
                    | Identity.Anonymous
                    | Identity.Refused -> None

                register.Value <- fun close -> registerFor { Principal = principal; Close = close }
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
                let openStream = push register.Value (tell host) context lifetime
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
