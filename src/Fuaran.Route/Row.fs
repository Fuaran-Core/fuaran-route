// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.Route

/// The methods a row may answer. A request with any other method matches no row.
[<RequireQualifiedAccess>]
type Method =
    | Get
    | Head
    | Post
    | Put
    | Patch
    | Delete
    | Options

[<RequireQualifiedAccess>]
module Method =

    /// The method as HTTP writes it.
    let write (method: Method) : string =
        match method with
        | Method.Get -> "GET"
        | Method.Head -> "HEAD"
        | Method.Post -> "POST"
        | Method.Put -> "PUT"
        | Method.Patch -> "PATCH"
        | Method.Delete -> "DELETE"
        | Method.Options -> "OPTIONS"

    /// Read a method, exactly as `write` writes it: HTTP compares methods with regard to case.
    let read (text: string) : Method option =
        match text with
        | "GET" -> Some Method.Get
        | "HEAD" -> Some Method.Head
        | "POST" -> Some Method.Post
        | "PUT" -> Some Method.Put
        | "PATCH" -> Some Method.Patch
        | "DELETE" -> Some Method.Delete
        | "OPTIONS" -> Some Method.Options
        | _ -> None

/// What a row answers: the methods it lists, and the paths its pattern matches. A row that answers GET does not
/// answer HEAD unless it lists it.
type Match = {
    Methods: Set<Method>
    Pattern: Pattern
}

/// How a row compares its literal text with a path.
[<RequireQualifiedAccess>]
type CaseRule =
    /// Character for character.
    | Exact
    /// With `A` to `Z` taken as `a` to `z`, and every other character as itself.
    | IgnoreAsciiCase

/// What serves a row. The set is closed, and every kind but the fallback carries the match it answers.
[<RequireQualifiedAccess>]
type Kind =
    /// A service contract mounted at a path.
    | Contract of Match
    /// A session held by the server: its call or its stream.
    | Session of Match
    /// A document.
    | Page of Match
    /// Read-only content.
    | Asset of Match
    /// The document answered to a GET no other row matched, outside the reserved prefixes. It has no pattern.
    | Fallback
    /// A call from another system.
    | Inbound of Match
    /// A handler written by hand against the request.
    | Raw of Match

/// The class of a row. It is a function of the row's kind (`Kind.classOf`) and is never stated.
[<RequireQualifiedAccess>]
type RouteClass =
    | Api
    | Page
    | Asset
    | Inbound

[<RequireQualifiedAccess>]
module Kind =

    /// The match a kind carries; the fallback has none.
    let matching (kind: Kind) : Match option =
        match kind with
        | Kind.Contract matching
        | Kind.Session matching
        | Kind.Page matching
        | Kind.Asset matching
        | Kind.Inbound matching
        | Kind.Raw matching -> Some matching
        | Kind.Fallback -> None

    /// The class of a row of this kind. A raw row has the class of an API: nothing is known of what it answers, so
    /// it gets the class that assumes least.
    let classOf (kind: Kind) : RouteClass =
        match kind with
        | Kind.Contract _
        | Kind.Session _
        | Kind.Raw _ -> RouteClass.Api
        | Kind.Page _
        | Kind.Fallback -> RouteClass.Page
        | Kind.Asset _ -> RouteClass.Asset
        | Kind.Inbound _ -> RouteClass.Inbound

    /// How rows of this kind compare literal text: pages and assets without regard to ASCII case, and every other
    /// kind exactly. The fallback compares only reserved prefixes, without regard to ASCII case.
    let caseRule (kind: Kind) : CaseRule =
        match kind with
        | Kind.Page _
        | Kind.Asset _
        | Kind.Fallback -> CaseRule.IgnoreAsciiCase
        | Kind.Contract _
        | Kind.Session _
        | Kind.Inbound _
        | Kind.Raw _ -> CaseRule.Exact

[<RequireQualifiedAccess>]
module RouteClass =

    /// Whether a row of this class calls for the cross-site check when it answers this method.
    let checksCrossSite (routeClass: RouteClass) (method: Method) : bool =
        match routeClass, method with
        | RouteClass.Inbound, _
        | _, Method.Options -> false
        | RouteClass.Api, _ -> true
        | (RouteClass.Page | RouteClass.Asset), (Method.Get | Method.Head) -> false
        | (RouteClass.Page | RouteClass.Asset), _ -> true

/// What a caller must satisfy. There is no default: a row that anyone may call says so, and says why.
[<RequireQualifiedAccess>]
type Requirement<'requirement> =
    /// Anyone may call the row, for the reason written.
    | Public of reason: string
    /// The caller must satisfy the application's own requirement.
    | Required of 'requirement

/// At most this many requests in each window.
type FloodLimit = {
    Requests: uint32
    WindowSeconds: uint32
}

/// What a row accepts at most. Every limit is written; `Flood = None` says there is no flood limit.
type Limits = {
    BodyBytes: uint64
    Flood: FloodLimit option
    TimeMilliseconds: uint32
}

/// Where a row is served.
type Exposure = {
    /// The schema versions the row serves; empty for a row that has none.
    SchemaVersions: string list
    /// Whether the row exists in a development build only.
    DevelopmentOnly: bool
}

/// One route: what it answers, what serves it, and what a caller must satisfy, stated together. `'requirement` is
/// the application's own.
type Row<'requirement> = {
    Kind: Kind
    Requirement: Requirement<'requirement>
    Limits: Limits
    Exposure: Exposure
}
