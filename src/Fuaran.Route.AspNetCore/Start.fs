// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.Route.AspNetCore

open System
open System.Reflection
open Fuaran.Route
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting.Server
open Microsoft.AspNetCore.HttpOverrides
open Microsoft.AspNetCore.Server.Kestrel.Core
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Options

/// What stands between a production application and its clients.
[<RequireQualifiedAccess>]
type Front =
    /// A proxy, which says who a request is from. The application does not start unless the framework's
    /// `ForwardedHeadersOptions` name a trusted one.
    | Proxy
    /// Nothing: a client connects to the application itself. The application does not start if the framework's
    /// `ForwardedHeadersOptions` name a header to read, since a client could then say who it is.
    | NoProxy

/// What the application runs as. It has no default.
[<RequireQualifiedAccess>]
type Posture =
    /// It serves its clients, and says what is in front of it.
    | Production of Front
    /// The trusted proxies are not looked at, and a warning says so at start.
    | Development

/// The limits the adapter sets on the server. A request past one of the first three is refused by the server, before
/// the decision sees it.
type ServerLimits = {
    /// The most header lines of a request.
    HeaderLines: int
    /// The most bytes of all header lines of a request together.
    HeaderBytes: int
    /// The most bytes of the request line, which holds the target.
    RequestLineBytes: int
    /// How long a connection with no request on it stays open.
    KeepAlive: TimeSpan
    /// How long the header lines of a request may take to come.
    RequestHeaders: TimeSpan
}

[<RequireQualifiedAccess>]
module ServerLimits =

    /// 100 header lines, 32768 bytes of them, a request line of 8192 bytes, 130 seconds with no request, and 30 seconds
    /// for the header lines.
    let standard: ServerLimits = {
        HeaderLines = 100
        HeaderBytes = 32768
        RequestLineBytes = 8192
        KeepAlive = TimeSpan.FromSeconds 130.
        RequestHeaders = TimeSpan.FromSeconds 30.
    }

/// Why an application does not start.
[<RequireQualifiedAccess>]
type StartFault =
    /// The server is not Kestrel. No other is known to hand over the target as it was received.
    | NotKestrel of server: string
    /// The runtime or the framework is older than the oldest release the adapter runs on.
    | BelowFloor of part: string * running: Version * floor: Version
    /// The posture is production behind a proxy, and no trusted proxy is named.
    | NoTrustedProxy
    /// The posture is production with no proxy in front, and the framework is told to read these forwarded headers.
    | ForwardedHeadersRead of headers: ForwardedHeaders
    /// The limit is zero or less.
    | LimitNotPositive of limit: string
    /// The server takes fewer header lines than a class of row allows.
    | TooFewHeaderLines of limit: int * needed: int64
    /// The server takes fewer bytes of header lines than one line can have in a class of row.
    | TooFewHeaderBytes of limit: int * needed: int64

    /// What is wrong, and what to set.
    override fault.ToString() =
        match fault with
        | NotKestrel server ->
            $"The server is {server}, and the adapter runs on Kestrel alone, because it needs the target as it was received. Serve the application with Kestrel."
        | BelowFloor(part, running, floor) ->
            $"{part} is {running}, and the oldest release the adapter runs on is {floor}. Install that release or a later one."
        | NoTrustedProxy ->
            "The posture is production behind a proxy, and no trusted proxy is named. Add the addresses of the proxies in front to `KnownIPNetworks` or `KnownProxies` with `services.Configure<ForwardedHeadersOptions>`. The framework's own entries for the local machine do not count, and with both lists empty the framework trusts every peer. An application with no proxy in front says so with `Front.NoProxy`."
        | ForwardedHeadersRead headers ->
            $"The posture is production with no proxy in front, and `ForwardedHeadersOptions` say to read forwarded headers ({headers}). With no proxy to send them, a client could, and say who it is. Leave `ForwardedHeaders` of those options at `None`, and do not set `ForwardedHeaders_Enabled`, which the variable `ASPNETCORE_FORWARDEDHEADERS_ENABLED` does. An application behind a proxy says so with `Front.Proxy`."
        | LimitNotPositive limit -> $"`{limit}` of the server limits is zero or less."
        | TooFewHeaderLines(limit, needed) ->
            $"`HeaderLines` of the server limits is {limit}, and the head rules allow {needed} header lines. Raise the one or lower the other."
        | TooFewHeaderBytes(limit, needed) ->
            $"`HeaderBytes` of the server limits is {limit}, and one header line that the head rules allow can take {needed} bytes. Raise the one or lower the other."

/// Raised where an application does not start, with every fault that was found.
type StartRefusedException(faults: StartFault list) =
    inherit
        InvalidOperationException(
            faults
            |> List.map (fun fault -> $"- {fault}")
            |> List.append [ "The application does not start:" ]
            |> String.concat Environment.NewLine
        )

    member _.Faults = faults

/// What an application starts in, as far as the adapter looks at it.
type Surroundings = {
    Server: IServer
    /// Each part of the platform that has a floor, and the version that runs.
    Versions: (string * Version) list
    ForwardedHeaders: ForwardedHeadersOptions
}

[<RequireQualifiedAccess>]
module Surroundings =

    /// The version of the framework the server is in, without what follows the number.
    let private frameworkVersion () : Version =
        let written =
            typeof<KestrelServer>.Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()

        match Version.TryParse((string written.InformationalVersion).Split('+', '-').[0]) with
        | true, version -> version
        | _ -> Version(0, 0)

    let ofApplication (app: IApplicationBuilder) : Surroundings = {
        Server = app.ApplicationServices.GetRequiredService<IServer>()
        Versions = [ ".NET", Environment.Version; "ASP.NET Core", frameworkVersion () ]
        ForwardedHeaders = app.ApplicationServices.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value
    }

/// What has to hold before an application serves a request.
[<RequireQualifiedAccess>]
module Start =

    /// The oldest release of .NET and of ASP.NET Core the adapter runs on. Published security advisories of the platform
    /// name releases of .NET 10 before it.
    let floor = Version(10, 0, 16)

    /// A character of a header line is at most three bytes of UTF-8. A server counts for the line itself 4 bytes in
    /// HTTP/1.1 and 32 in HTTP/2.
    let private bytesOfLine (characters: uint32) = 3L * int64 characters + 32L

    let private limitFaults (limits: ServerLimits) (headers: HeaderLimits) : StartFault list =
        let classes = [ headers.Api; headers.Page; headers.Asset; headers.Inbound ]
        let lines = classes |> List.map (fun limit -> int64 limit.Fields) |> List.max

        let bytes =
            classes |> List.map (fun limit -> bytesOfLine limit.Characters) |> List.max

        [
            for name, isPositive in
                [
                    nameof limits.HeaderLines, limits.HeaderLines > 0
                    nameof limits.HeaderBytes, limits.HeaderBytes > 0
                    nameof limits.RequestLineBytes, limits.RequestLineBytes > 0
                    nameof limits.KeepAlive, limits.KeepAlive > TimeSpan.Zero
                    nameof limits.RequestHeaders, limits.RequestHeaders > TimeSpan.Zero
                ] do
                if not isPositive then
                    StartFault.LimitNotPositive name

            if limits.HeaderLines > 0 && int64 limits.HeaderLines < lines then
                StartFault.TooFewHeaderLines(limits.HeaderLines, lines)

            if limits.HeaderBytes > 0 && int64 limits.HeaderBytes < bytes then
                StartFault.TooFewHeaderBytes(limits.HeaderBytes, bytes)
        ]

    /// Whether a proxy is named beside those the framework's options have when nobody has set them.
    let private namesProxy (options: ForwardedHeadersOptions) : bool =
        let unset = ForwardedHeadersOptions()

        Seq.exists (unset.KnownIPNetworks.Contains >> not) options.KnownIPNetworks
        || Seq.exists (unset.KnownProxies.Contains >> not) options.KnownProxies

    /// Every reason not to start. There is no early exit.
    let faults
        (surroundings: Surroundings)
        (posture: Posture)
        (limits: ServerLimits)
        (rules: HeadRules)
        : StartFault list =
        [
            let server = surroundings.Server.GetType()

            // The class of the server is not public, so it is known by where it comes from.
            if server.Assembly <> typeof<KestrelServer>.Assembly then
                StartFault.NotKestrel server.FullName

            for part, running in surroundings.Versions do
                if running < floor then
                    StartFault.BelowFloor(part, running, floor)

            let forwarded = surroundings.ForwardedHeaders

            match posture with
            | Posture.Production Front.Proxy when not (namesProxy forwarded) -> StartFault.NoTrustedProxy
            | Posture.Production Front.NoProxy when forwarded.ForwardedHeaders <> ForwardedHeaders.None ->
                StartFault.ForwardedHeadersRead forwarded.ForwardedHeaders
            | Posture.Production _
            | Posture.Development -> ()

            yield! limitFaults limits rules.Headers
        ]
