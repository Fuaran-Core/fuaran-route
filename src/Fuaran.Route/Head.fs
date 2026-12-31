// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.Route

/// One header line as the server read it.
[<Struct>]
type HeaderField = { Field: string; Content: string }

/// A request before its body, as the server received it. It is data: any text may be null, empty or hostile, and a
/// null is read as an empty text.
type RequestHead = {
    Method: string
    /// The request target as it was received, before anything was decoded or removed.
    Target: string
    /// Every header line, the host's among them, in order. A line that was repeated is here more than once.
    Headers: HeaderField list
    /// Whether a body follows that no header announces, as HTTP/2 and HTTP/3 allow.
    UnannouncedBody: bool
}

/// The most header lines a request may have, and the most characters one line's name and content may have together.
type HeaderLimit = { Fields: uint32; Characters: uint32 }

/// The header limit of each class of row.
type HeaderLimits = {
    Api: HeaderLimit
    Page: HeaderLimit
    Asset: HeaderLimit
    Inbound: HeaderLimit
}

/// What the head step needs that a surface does not hold.
type HeadRules = {
    /// The hosts this application answers for, each as a `Host` header writes it, with the port where there is one.
    /// An empty list declares no host, and every request is then refused.
    Hosts: string list
    Headers: HeaderLimits
    /// Whether this is a development build. In any other, a row that exists in a development build only is not there.
    DevelopmentBuild: bool
}

/// Why a request is refused: one member for each way the head step, then each stage, and then the serving of an
/// admitted request can refuse. The set is closed, and a reason never carries text of the request.
[<RequireQualifiedAccess>]
type Reason =
    /// The target does not begin with `/`: it is in absolute form, or in no form a row can answer.
    | NotOriginForm
    /// The path holds `%2F`.
    | EncodedSlash
    /// The path holds a segment `.` or `..`, either dot written plainly or as `%2E`.
    | DotSegment
    /// The path holds `\` or `%5C`.
    | Backslash
    /// The target holds U+0000 or `%00`.
    | Nul
    /// The target holds the start of a UTF-8 sequence longer than its character needs, percent-encoded.
    | OverlongEncoding
    /// The path holds a `%` that two hexadecimal digits do not follow.
    | MalformedEncoding
    /// The request has no host, more than one, or one that is not declared.
    | HostNotDeclared
    /// No row answers the path under any method.
    | NoRow
    /// Rows answer the path, and none under the request's method.
    | MethodNotAnswered
    /// The row takes no body, and the request has one or may have.
    | BodyNotTaken
    /// The request has more header lines than the row's class allows.
    | TooManyHeaders
    /// A header line is larger than the row's class allows.
    | HeaderTooLarge
    /// The identify stage found that what the request presented is not good, and the row is not public.
    | CredentialRefused
    /// Nobody was identified, and the row is not public.
    | NotIdentified
    /// The request came from another site, on a row whose class calls for the check.
    | CrossSite
    /// The admit stage did not admit the caller.
    | NotAdmitted
    /// The flood stage found the caller past the row's limit.
    | FloodLimitReached
    /// More of the body came than the row's limit. The decision never answers this reason or one that follows: each
    /// comes of serving a request, in `Serve`.
    | BodyPastLimit
    /// The verifier of an inbound row did not verify the bytes that came.
    | NotVerified
    /// The request was not answered within the row's time.
    | TimeLimitReached
    /// A function of the application raised, or what it answered cannot be written as a response.
    | ServingFailed

/// What a refusal tells the client. The set is closed, and `Response.ofTold` is the response each is answered with.
[<RequireQualifiedAccess>]
type Told =
    | BadRequest
    | NotFound
    /// The path answers these methods, and not the one that was asked.
    | MethodNotAllowed of allowed: Set<Method>
    | BodyTooLarge
    | HeadersTooLarge
    | SignIn
    | Forbidden
    | TooManyRequests
    /// The request was not answered in time.
    | TimedOut
    /// The application failed. It says nothing of how.
    | Failed

/// A refusal: the reason, which is for the application, and what the client is told.
type Refused = { Reason: Reason; Told: Told }

/// A request the head step matched to a row. Only `Decision.head` makes one.
[<Sealed>]
type MatchedRequest<'requirement>
    internal (request: RequestHead, method: Method, row: Row<'requirement>, captures: Captured list) =

    member _.Request = request
    member _.Method = method
    member _.Row = row

    /// What the captures of the row's pattern read of the path, in order, as the path spelt it.
    member _.Captures = captures

module internal Refused =

    /// What a reason tells the client. `allowed` is the methods the path may be said to answer, and only
    /// `MethodNotAnswered` reads it.
    let private tells (allowed: Set<Method>) (reason: Reason) : Told =
        match reason with
        | Reason.NotOriginForm
        | Reason.EncodedSlash
        | Reason.DotSegment
        | Reason.Backslash
        | Reason.Nul
        | Reason.OverlongEncoding
        | Reason.MalformedEncoding
        | Reason.HostNotDeclared -> Told.BadRequest
        | Reason.NoRow -> Told.NotFound
        | Reason.MethodNotAnswered ->
            if allowed.IsEmpty then
                Told.NotFound
            else
                Told.MethodNotAllowed allowed
        | Reason.BodyNotTaken
        | Reason.BodyPastLimit -> Told.BodyTooLarge
        | Reason.TooManyHeaders
        | Reason.HeaderTooLarge -> Told.HeadersTooLarge
        | Reason.CredentialRefused
        | Reason.NotIdentified -> Told.SignIn
        | Reason.CrossSite
        | Reason.NotAdmitted
        | Reason.NotVerified -> Told.Forbidden
        | Reason.FloodLimitReached -> Told.TooManyRequests
        | Reason.TimeLimitReached -> Told.TimedOut
        | Reason.ServingFailed -> Told.Failed

    let because (reason: Reason) : Refused = {
        Reason = reason
        Told = tells Set.empty reason
    }

    let methodNotAnswered (allowed: Set<Method>) : Refused = {
        Reason = Reason.MethodNotAnswered
        Told = tells allowed Reason.MethodNotAnswered
    }

    /// A refusal by a row. A row of a development build tells the client that nothing is there.
    let by (row: Row<'requirement>) (reason: Reason) : Refused =
        if row.Exposure.DevelopmentOnly then
            {
                Reason = reason
                Told = Told.NotFound
            }
        else
            because reason

/// The rules on a request target. Each refuses, and none repairs.
module internal Target =

    /// The byte that is percent-encoded at this position, or -1.
    let private encodedAt (text: string) (at: int) : int =
        if
            at + 2 < text.Length
            && text.[at] = '%'
            && System.Char.IsAsciiHexDigit text.[at + 1]
            && System.Char.IsAsciiHexDigit text.[at + 2]
        then
            System.Convert.ToInt32(text.Substring(at + 1, 2), 16)
        else
            -1

    let private anyPosition (holds: int -> bool) (text: string) : bool =
        let mutable at = 0

        while at < text.Length && not (holds at) do
            at <- at + 1

        at < text.Length

    let private holds (character: char) (text: string) =
        text.Contains character
        || anyPosition (fun at -> encodedAt text at = int character) text

    /// Whether two bytes begin a UTF-8 sequence longer than its character needs. The last two forms are those of the
    /// five and six bytes an older definition had.
    let private isOverlong (first: int) (next: int) =
        match first with
        | 0xC0
        | 0xC1 -> next >= 0x80 && next <= 0xBF
        | 0xE0 -> next >= 0x80 && next <= 0x9F
        | 0xF0 -> next >= 0x80 && next <= 0x8F
        | 0xF8 -> next >= 0x80 && next <= 0x87
        | 0xFC -> next >= 0x80 && next <= 0x83
        | _ -> false

    let private isDotSegment (segment: string) =
        match segment.Replace("%2E", ".").Replace("%2e", ".") with
        | "."
        | ".." -> true
        | _ -> false

    /// The target up to its query.
    let path (target: string) : string =
        match target.IndexOf '?' with
        | -1 -> target
        | query -> target.Substring(0, query)

    /// Why a target is refused before anything is matched, if it is. The rules about how a path divides read the path.
    /// The rules about what a character is read the query too.
    let refusal (target: string) : Reason option =
        let path = path target

        if not (path.StartsWith '/') then
            Some Reason.NotOriginForm
        elif anyPosition (fun at -> encodedAt path at = int '/') path then
            Some Reason.EncodedSlash
        elif Array.exists isDotSegment (path.Split '/') then
            Some Reason.DotSegment
        elif holds '\\' path then
            Some Reason.Backslash
        elif holds '\000' target then
            Some Reason.Nul
        elif anyPosition (fun at -> isOverlong (encodedAt target at) (encodedAt target (at + 3))) target then
            Some Reason.OverlongEncoding
        elif anyPosition (fun at -> path.[at] = '%' && encodedAt path at < 0) path then
            Some Reason.MalformedEncoding
        else
            None

    /// A text with every percent-encoded ASCII character written plainly. It is compared with, and never matched on
    /// or handed on.
    let plain (text: string) : string =
        let written = System.Text.StringBuilder()
        let mutable at = 0

        while at < text.Length do
            match encodedAt text at with
            | byte when byte >= 0 && byte < 0x80 ->
                written.Append(char byte) |> ignore
                at <- at + 3
            | _ ->
                written.Append text.[at] |> ignore
                at <- at + 1

        written.ToString()

/// The rules on the host, the headers and the body.
module internal Headers =

    /// The content of every line with this name, compared without regard to ASCII case.
    let private contents (name: string) (request: RequestHead) : string list =
        request.Headers
        |> List.filter (fun header -> Matching.sameText CaseRule.IgnoreAsciiCase name header.Field)
        |> List.map _.Content

    /// Exactly one host, not empty, and on the list.
    let namesDeclaredHost (rules: HeadRules) (request: RequestHead) : bool =
        match contents "host" request with
        | [ host ] when host <> "" ->
            rules.Hosts
            |> List.exists (fun declared ->
                not (isNull declared)
                && Matching.sameText CaseRule.IgnoreAsciiCase declared host)
        | _ -> false

    let private isZero (length: string) =
        length <> "" && String.forall (fun c -> c = '0') length

    /// Whether the request has a body or may have one. A content length that is not written as zero is taken for one,
    /// whatever it says.
    let announceBody (request: RequestHead) : bool =
        request.UnannouncedBody
        || not (contents "transfer-encoding" request).IsEmpty
        || not (List.forall isZero (contents "content-length" request))

    /// Why a row refuses a request it matches, if it does: a body the row does not take, or the header limit of its
    /// class.
    let refusal (rules: HeadRules) (row: Row<'requirement>) (request: RequestHead) : Reason option =
        let limit =
            match Kind.classOf row.Kind with
            | RouteClass.Api -> rules.Headers.Api
            | RouteClass.Page -> rules.Headers.Page
            | RouteClass.Asset -> rules.Headers.Asset
            | RouteClass.Inbound -> rules.Headers.Inbound

        if row.Limits.BodyBytes = 0UL && announceBody request then
            Some Reason.BodyNotTaken
        elif uint64 request.Headers.Length > uint64 limit.Fields then
            Some Reason.TooManyHeaders
        elif
            request.Headers
            |> List.exists (fun header ->
                int64 header.Field.Length + int64 header.Content.Length > int64 limit.Characters)
        then
            Some Reason.HeaderTooLarge
        else
            None

module internal Head =

    let private orEmpty (text: string) = if isNull text then "" else text

    /// The request with every null read as empty, so that no rule meets one.
    let private read (request: RequestHead) : RequestHead =
        if isNull (box request) then
            {
                Method = ""
                Target = ""
                Headers = []
                UnannouncedBody = false
            }
        else
            {
                Method = orEmpty request.Method
                Target = orEmpty request.Target
                Headers =
                    if isNull (box request.Headers) then
                        []
                    else
                        request.Headers
                        |> List.map (fun header -> {
                            Field = orEmpty header.Field
                            Content = orEmpty header.Content
                        })
                UnannouncedBody = request.UnannouncedBody
            }

    /// Whether a path is under a reserved prefix once both are written plainly.
    let private isReservedPlainly (validated: ValidatedSurface<'requirement>) (path: string) =
        let plainly (segment: Segment) =
            match segment with
            | Segment.Literal text -> Segment.Literal(Target.plain text)
            | other -> other

        match Path.segments path with
        | Some segments ->
            let segments = List.map Target.plain segments

            validated.Surface.ReservedPrefixes
            |> List.exists (List.map plainly >> Surface.isUnder segments)
        | None -> false

    /// The answer of the surface as this build has it. The fallback does not answer for a reserved prefix that the
    /// path spells in another way.
    let private answer (rules: HeadRules) (validated: ValidatedSurface<'requirement>) (path: string) (method: string) =
        let exists (row: Row<'requirement>) =
            rules.DevelopmentBuild || not row.Exposure.DevelopmentOnly

        Surface.answerAmong exists validated { Method = method; Path = path }
        |> Option.filter (fun answer -> not (answer.Row.Kind.IsFallback && isReservedPlainly validated path))

    let private methods = [
        Method.Get
        Method.Head
        Method.Post
        Method.Put
        Method.Patch
        Method.Delete
        Method.Options
    ]

    /// Why no row answered: nothing answers the path, or something does under another method.
    let private unmatched (answer: string -> Answer<'requirement> option) : Refused =
        let answering =
            methods
            |> List.choose (fun method ->
                answer (Method.write method)
                |> Option.map (fun answer -> method, answer.Row.Exposure.DevelopmentOnly))

        if answering.IsEmpty then
            Refused.because Reason.NoRow
        else
            answering
            |> List.filter (snd >> not)
            |> List.map fst
            |> Set.ofList
            |> Refused.methodNotAnswered

    /// The head step. A refusal comes with the row that made it, where one had matched.
    let step
        (rules: HeadRules)
        (validated: ValidatedSurface<'requirement>)
        (request: RequestHead)
        : Result<MatchedRequest<'requirement>, Row<'requirement> option * Refused> =
        let request = read request

        match Target.refusal request.Target with
        | Some reason -> Error(None, Refused.because reason)
        | None when not (Headers.namesDeclaredHost rules request) -> Error(None, Refused.because Reason.HostNotDeclared)
        | None ->
            let answer = answer rules validated (Target.path request.Target)

            match Method.read request.Method, answer request.Method with
            | Some method, Some found ->
                match Headers.refusal rules found.Row request with
                | Some reason -> Error(Some found.Row, Refused.by found.Row reason)
                | None -> Ok(MatchedRequest(request, method, found.Row, found.Captures))
            | _ -> Error(None, unmatched answer)
