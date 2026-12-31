// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

/// The repository's root and its corpus, read as library values.
module Fuaran.Route.Tests.Corpus

open System
open System.IO
open System.Text.Json
open Fuaran.Route

let repoRoot: string =
    let rec above (dir: DirectoryInfo) =
        if isNull dir then
            failwith "no Fuaran.Route.slnx above the test binaries"
        elif File.Exists(Path.Combine(dir.FullName, "Fuaran.Route.slnx")) then
            dir.FullName
        else
            above dir.Parent

    above (DirectoryInfo AppContext.BaseDirectory)

let private text (name: string) (e: JsonElement) : string = e.GetProperty(name).GetString()

let private items (name: string) (e: JsonElement) : JsonElement list =
    List.ofSeq (e.GetProperty(name).EnumerateArray())

let private tryProperty (name: string) (e: JsonElement) : JsonElement option =
    match e.TryGetProperty name with
    | true, value -> Some value
    | _ -> None

/// A flag that is false where it is left out.
let private isTrue (name: string) (e: JsonElement) : bool =
    tryProperty name e |> Option.exists _.GetBoolean()

let private segment (e: JsonElement) : Segment =
    match tryProperty "literal" e, tryProperty "trailing" e with
    | Some literal, _ -> Segment.Literal(literal.GetString())
    | _, Some trailing -> Segment.Trailing(trailing.GetString())
    | _ ->
        let reads =
            match text "reads" e with
            | "text" -> Capture.Text
            | "integer" -> Capture.Integer
            | "identifier" -> Capture.Identifier
            | other -> failwithf "no capture type %s" other

        Segment.Capture(text "before" e, text "name" e, reads, text "after" e)

let private segments (e: JsonElement) : Pattern =
    e.EnumerateArray() |> Seq.map segment |> List.ofSeq

/// A pattern in the corpus is its text form, or, where the text form cannot say it, its segments.
let private pattern (e: JsonElement) : Pattern =
    if e.ValueKind = JsonValueKind.Array then
        segments e
    else
        match Pattern.read (e.GetString()) with
        | Ok value -> value
        | Error why -> failwithf "the corpus's pattern %s does not read: %A" (e.GetString()) why

let private limits: Limits = {
    BodyBytes = 0UL
    Flood = None
    TimeMilliseconds = 1000u
}

let private exposure: Exposure = {
    SchemaVersions = []
    DevelopmentOnly = false
}

let row (kind: Kind) (requirement: Requirement<'requirement>) : Row<'requirement> = {
    Kind = kind
    Requirement = requirement
    Limits = limits
    Exposure = exposure
}

let private readKind (e: JsonElement) : Kind =
    match text "kind" e with
    | "fallback" -> Kind.Fallback
    | name ->
        let matching = {
            Methods =
                items "methods" e
                |> List.map (_.GetString() >> Method.read >> Option.get)
                |> Set.ofList
            Pattern = pattern (e.GetProperty "pattern")
        }

        match name with
        | "contract" -> Kind.Contract matching
        | "session" -> Kind.Session matching
        | "page" -> Kind.Page matching
        | "asset" -> Kind.Asset matching
        | "inbound" -> Kind.Inbound matching
        | "raw" -> Kind.Raw matching
        | other -> failwithf "no kind %s" other

let private readRow (e: JsonElement) : Row<string> =
    let requirement = e.GetProperty "requirement"

    {
        row
            (readKind e)
            (match tryProperty "public" requirement with
             | Some reason -> Requirement.Public(reason.GetString())
             | None -> Requirement.Required(text "required" requirement)) with
            Limits = {
                TimeMilliseconds =
                    tryProperty "timeMilliseconds" e
                    |> Option.map _.GetUInt32()
                    |> Option.defaultValue limits.TimeMilliseconds
                BodyBytes = tryProperty "bodyBytes" e |> Option.map _.GetUInt64() |> Option.defaultValue 0UL
                Flood =
                    tryProperty "flood" e
                    |> Option.map (fun flood -> {
                        Requests = flood.GetProperty("requests").GetUInt32()
                        WindowSeconds = flood.GetProperty("windowSeconds").GetUInt32()
                    })
            }
            Exposure = {
                exposure with
                    DevelopmentOnly = isTrue "developmentOnly" e
            }
    }

let private surface (e: JsonElement) : Surface<string> = {
    Rows = items "rows" e |> List.map readRow
    ReservedPrefixes = items "reserved" e |> List.map pattern
}

let private vectors (file: string) : JsonElement list =
    use document =
        JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, "corpus", file)))

    // Cloned, so an element outlives the document it was read from.
    document.RootElement.GetProperty("vectors").EnumerateArray()
    |> Seq.map _.Clone()
    |> List.ofSeq

type PatternVector = {
    Text: string
    Expected: Result<Pattern, NotAPattern>
}

let private patternDefect (name: string) (at: unit -> int) : PatternDefect =
    match name with
    | "noSegment" -> PatternDefect.NoSegment
    | "notPathText" -> PatternDefect.NotPathText(at ())
    | "afterTrailing" -> PatternDefect.AfterTrailing(at ())
    | "badName" -> PatternDefect.BadName(at ())
    | "repeatedName" -> PatternDefect.RepeatedName(at ())
    | other -> failwithf "no pattern defect %s" other

let patterns: Lazy<PatternVector list> =
    lazy
        (vectors "patterns.json"
         |> List.map (fun e -> {
             Text = text "text" e
             Expected =
                 match tryProperty "pattern" e with
                 | Some read -> Ok(segments read)
                 | None ->
                     let refused = e.GetProperty "refused"

                     let at () =
                         refused.GetProperty("segment").GetInt32()

                     Error(
                         match text "reason" refused with
                         | "notRooted" -> NotAPattern.NotRooted
                         | "unmatchedBrace" -> NotAPattern.UnmatchedBrace(at ())
                         | "notACapture" -> NotAPattern.NotACapture(at ())
                         | "secondCapture" -> NotAPattern.SecondCapture(at ())
                         | "textAroundTrailing" -> NotAPattern.TextAroundTrailing(at ())
                         | defect -> NotAPattern.Defect(patternDefect defect at)
                     )
         }))

type RequestVector = {
    Name: string
    Surface: Surface<string>
    /// Each request, with the position of the row that answers it.
    Requests: (Request * int option) list
}

let requests: Lazy<RequestVector list> =
    lazy
        (vectors "requests.json"
         |> List.map (fun e -> {
             Name = text "name" e
             Surface = surface (e.GetProperty "surface")
             Requests =
                 items "requests" e
                 |> List.map (fun r ->
                     let row = r.GetProperty "row"

                     {
                         Method = text "method" r
                         Path = text "path" r
                     },
                     if row.ValueKind = JsonValueKind.Null then
                         None
                     else
                         Some(row.GetInt32()))
         }))

type RefusalVector = {
    Name: string
    RawRows: RawRows
    Surface: Surface<string>
    Refusals: Refusal list
}

let private refusal (e: JsonElement) : Refusal =
    let int (name: string) = e.GetProperty(name).GetInt32()
    let at () = int "segment"

    match text "refusal" e with
    | "pattern" -> Refusal.Pattern(int "row", patternDefect (text "defect" e) at)
    | "noMethod" -> Refusal.NoMethod(int "row")
    | "noReason" -> Refusal.NoReason(int "row")
    | "rawRow" -> Refusal.RawRow(int "row")
    | "overlap" ->
        Refusal.Overlap(
            int "row",
            int "other",
            {
                Method = text "method" e
                Path = text "path" e
            }
        )
    | "secondFallback" -> Refusal.SecondFallback(int "row", int "other")
    | "prefix" ->
        Refusal.Prefix(
            int "prefix",
            match text "defect" e with
            | "noSegment" -> PrefixDefect.NoSegment
            | "notLiteral" -> PrefixDefect.NotLiteral(at ())
            | "emptySegment" -> PrefixDefect.EmptySegment(at ())
            | "notPathText" -> PrefixDefect.NotPathText(at ())
            | other -> failwithf "no prefix defect %s" other
        )
    | "repeatedPrefix" -> Refusal.RepeatedPrefix(int "prefix", int "other")
    | other -> failwithf "no refusal %s" other

let refusals: Lazy<RefusalVector list> =
    lazy
        (vectors "refusals.json"
         |> List.map (fun e -> {
             Name = text "name" e
             RawRows =
                 match text "rawRows" e with
                 | "allowed" -> RawRows.Allowed
                 | "refused" -> RawRows.Refused
                 | other -> failwithf "no raw-row condition %s" other
             Surface = surface (e.GetProperty "surface")
             Refusals = items "refusals" e |> List.map refusal
         }))

let private headRules (e: JsonElement) : HeadRules =
    let limitOf (routeClass: string) : HeaderLimit =
        let limit = e.GetProperty("headers").GetProperty routeClass

        {
            Fields = limit.GetProperty("fields").GetUInt32()
            Characters = limit.GetProperty("characters").GetUInt32()
        }

    {
        Hosts = items "hosts" e |> List.map _.GetString()
        Headers = {
            Api = limitOf "api"
            Page = limitOf "page"
            Asset = limitOf "asset"
            Inbound = limitOf "inbound"
        }
        DevelopmentBuild = isTrue "developmentBuild" e
    }

/// A request; one whose headers are left out has the one that names the host most surfaces here are for.
let private requestHead (e: JsonElement) : RequestHead = {
    Method = text "method" e
    Target = text "target" e
    Headers =
        match tryProperty "headers" e with
        | None -> [
            {
                Field = "Host"
                Content = "app.example"
            }
          ]
        | Some headers ->
            headers.EnumerateArray()
            |> Seq.map (fun header -> {
                Field = header.[0].GetString()
                Content = header.[1].GetString()
            })
            |> List.ofSeq
    UnannouncedBody = isTrue "unannouncedBody" e
}

let private refused (e: JsonElement) : Refused = {
    Reason =
        match text "refused" e with
        | "notOriginForm" -> Reason.NotOriginForm
        | "encodedSlash" -> Reason.EncodedSlash
        | "dotSegment" -> Reason.DotSegment
        | "backslash" -> Reason.Backslash
        | "nul" -> Reason.Nul
        | "overlongEncoding" -> Reason.OverlongEncoding
        | "malformedEncoding" -> Reason.MalformedEncoding
        | "hostNotDeclared" -> Reason.HostNotDeclared
        | "noRow" -> Reason.NoRow
        | "methodNotAnswered" -> Reason.MethodNotAnswered
        | "bodyNotTaken" -> Reason.BodyNotTaken
        | "tooManyHeaders" -> Reason.TooManyHeaders
        | "headerTooLarge" -> Reason.HeaderTooLarge
        | "credentialRefused" -> Reason.CredentialRefused
        | "notIdentified" -> Reason.NotIdentified
        | "crossSite" -> Reason.CrossSite
        | "notAdmitted" -> Reason.NotAdmitted
        | "floodLimitReached" -> Reason.FloodLimitReached
        | "bodyPastLimit" -> Reason.BodyPastLimit
        | "notVerified" -> Reason.NotVerified
        | "timeLimitReached" -> Reason.TimeLimitReached
        | "servingFailed" -> Reason.ServingFailed
        | other -> failwithf "no reason %s" other
    Told =
        match text "told" e with
        | "badRequest" -> Told.BadRequest
        | "notFound" -> Told.NotFound
        | "methodNotAllowed" ->
            items "allowed" e
            |> List.map (_.GetString() >> Method.read >> Option.get)
            |> Set.ofList
            |> Told.MethodNotAllowed
        | "bodyTooLarge" -> Told.BodyTooLarge
        | "headersTooLarge" -> Told.HeadersTooLarge
        | "signIn" -> Told.SignIn
        | "forbidden" -> Told.Forbidden
        | "tooManyRequests" -> Told.TooManyRequests
        | "timedOut" -> Told.TimedOut
        | "failed" -> Told.Failed
        | other -> failwithf "nothing told is %s" other
}

let private matched (e: JsonElement) : Observed.Matched = {
    Row = e.GetProperty("row").GetInt32()
    Captures =
        items "captures" e
        |> List.map (fun capture -> {
            Name = capture.[0].GetString()
            Value = capture.[1].GetString()
        })
}

type HeadVector = {
    Name: string
    Surface: Surface<string>
    Rules: HeadRules
    /// Each request, with the row that answers it or why it is refused.
    Requests: (RequestHead * Result<Observed.Matched, Refused>) list
}

let heads: Lazy<HeadVector list> =
    lazy
        (vectors "heads.json"
         |> List.map (fun e -> {
             Name = text "name" e
             Surface = surface (e.GetProperty "surface")
             Rules = headRules (e.GetProperty "rules")
             Requests =
                 items "requests" e
                 |> List.map (fun r ->
                     requestHead r,
                     match tryProperty "refused" r with
                     | Some _ -> Error(refused r)
                     | None -> Ok(matched r))
         }))

type DecisionVector = {
    Name: string
    Surface: Surface<string>
    Rules: HeadRules
    Request: RequestHead
    Stages: Stages<string, string, string>
    /// The stages that are asked, by name, in order.
    Calls: string list
    Verdict: Observed.Answered<string, string, string>
}

/// Stages that answer what a vector says. One it leaves out raises when it is asked.
let private stages (e: JsonElement) : Stages<string, string, string> =
    let answer (name: string) (read: JsonElement -> 'answer) : Async<'answer> = async {
        match tryProperty name e with
        | Some value -> return read value
        | None -> return failwithf "the stage %s was asked" name
    }

    {
        Identify =
            fun _ ->
                answer "identify" (fun value ->
                    if value.ValueKind = JsonValueKind.Object then
                        Identity.Identified(text "principal" value)
                    else
                        match value.GetString() with
                        | "anonymous" -> Identity.Anonymous
                        | "refused" -> Identity.Refused
                        | other -> failwithf "no identity %s" other)
        IsCrossSite = fun _ -> answer "crossSite" _.GetBoolean()
        Narrow = fun _ _ -> answer "narrow" _.GetString()
        Admit =
            fun _ _ _ ->
                answer "admit" (fun value ->
                    match value.GetString() with
                    | "admitted" -> Admittance.Admitted
                    | "needsApproval" -> Admittance.NeedsApproval
                    | "refused" -> Admittance.Refused
                    | other -> failwithf "no admittance %s" other)
        IsWithinFloodLimit = fun _ _ _ _ -> answer "withinFloodLimit" _.GetBoolean()
    }

let private caller (e: JsonElement) : Caller<string, string> =
    let caller = e.GetProperty "caller"

    if caller.ValueKind = JsonValueKind.Object then
        Caller.Identified(text "principal" caller, text "scope" caller)
    else
        Caller.Anonymous

let private verdict (e: JsonElement) : Observed.Answered<string, string, string> =
    match tryProperty "serve" e, tryProperty "needsApproval" e with
    | Some served, _ -> Observed.Answered.Serve(caller served, matched served)
    | _, Some waiting ->
        Observed.Answered.NeedsApproval(
            text "principal" waiting,
            text "scope" waiting,
            text "requirement" waiting,
            matched waiting
        )
    | _ -> Observed.Answered.Refused(refused e)

let decisions: Lazy<DecisionVector list> =
    lazy
        (vectors "decisions.json"
         |> List.map (fun e -> {
             Name = text "name" e
             Surface = surface (e.GetProperty "surface")
             Rules = headRules (e.GetProperty "rules")
             Request = requestHead (e.GetProperty "request")
             Stages = stages (e.GetProperty "stages")
             Calls = items "calls" e |> List.map _.GetString()
             Verdict = verdict (e.GetProperty "verdict")
         }))

(* ---- serving ---- *)

/// The names of a list of texts, read.
let private texts (name: string) (e: JsonElement) : string list = items name e |> List.map _.GetString()

type ServingVector = {
    Name: string
    Surface: Surface<string>
    /// The case over the surface once it is validated.
    Case: ValidatedSurface<string> -> Served.Case<string, string, string>
    Expected: Served.Found<string, string>
}

let servings: Lazy<ServingVector list> =
    lazy
        (vectors "servings.json"
         |> List.map (fun e ->
             let record = e.GetProperty "record"
             let response = e.GetProperty "response"

             {
                 Name = text "name" e
                 Surface = surface (e.GetProperty "surface")
                 Case =
                     fun surface -> {
                         Surface = surface
                         Rules = headRules (e.GetProperty "rules")
                         Stages = stages (e.GetProperty "stages")
                         Request = requestHead (e.GetProperty "request")
                         Pieces = texts "body" e
                         Verified = tryProperty "verified" e |> Option.map _.GetBoolean()
                         Handling =
                             match text "handler" e with
                             | "reads" -> Served.Handling.Reads
                             | "ignoresTheBody" -> Served.Handling.IgnoresTheBody
                             | "raises" -> Served.Handling.Raises
                             | "runsOutOfTime" -> Served.Handling.RunsOutOfTime
                             | other -> failwithf "no handler %s" other
                     }
                 Expected = {
                     Ran =
                         tryProperty "ran" e
                         |> Option.map (fun ran -> {
                             Row = ran.GetProperty("row").GetInt32()
                             Caller = caller ran
                             Read = texts "read" ran
                         })
                     Status = response.GetProperty("status").GetInt32()
                     Headers =
                         match tryProperty "allow" response with
                         | Some allow -> [
                             {
                                 Field = "Allow"
                                 Content = allow.GetString()
                             }
                           ]
                         | None -> []
                     Body =
                         tryProperty "body" response
                         |> Option.map _.GetString()
                         |> Option.defaultValue ""
                     Noted = {
                         Row = tryProperty "row" record |> Option.map _.GetInt32()
                         Verdict =
                             tryProperty "verdict" record
                             |> Option.map (fun verdict ->
                                 match verdict.GetString() with
                                 | "serve" -> ServeVerdict.Serve
                                 | "needsApproval" -> ServeVerdict.NeedsApproval
                                 | "refused" -> ServeVerdict.Refused
                                 | other -> failwithf "no verdict %s" other)
                         Outcome =
                             match tryProperty "refused" record with
                             | Some _ -> ServeOutcome.Refused(refused record)
                             | None -> ServeOutcome.Answered
                     }
                 }
             }))

type BindingVector = {
    Name: string
    Surface: Surface<string>
    /// The kind each binding names, its form, and whether it has a verifier.
    Bindings: (Kind * HandlerForm * bool) list
    Faults: BindingFault list
}

let bindings: Lazy<BindingVector list> =
    lazy
        (vectors "bindings.json"
         |> List.map (fun e -> {
             Name = text "name" e
             Surface = surface (e.GetProperty "surface")
             Bindings =
                 items "bindings" e
                 |> List.map (fun binding ->
                     readKind binding,
                     (match text "form" binding with
                      | "typed" -> HandlerForm.Typed
                      | "program" -> HandlerForm.Program
                      | "raw" -> HandlerForm.Raw
                      | other -> failwithf "no form %s" other),
                     isTrue "verifier" binding)
             Faults =
                 items "faults" e
                 |> List.map (fun fault ->
                     let int (name: string) = fault.GetProperty(name).GetInt32()

                     match text "fault" fault with
                     | "noHandler" -> BindingFault.NoHandler(int "row")
                     | "noSuchRow" -> BindingFault.NoSuchRow(int "binding")
                     | "noVerifier" -> BindingFault.NoVerifier(int "binding")
                     | "verifierNotInbound" -> BindingFault.VerifierNotInbound(int "binding")
                     | "secondHandler" -> BindingFault.SecondHandler(int "binding", int "other")
                     | other -> failwithf "no fault %s" other)
         }))

(* ---- the replay record ---- *)

type ReplayVector = {
    Name: string
    /// Each act, with what it is answered.
    Acts: (ReplayActs.Placed * ReplayActs.Answer) list
}

let private milliseconds (name: string) (e: JsonElement) : TimeSpan =
    TimeSpan.FromMilliseconds(e.GetProperty(name).GetInt64())

let private replayAct (e: JsonElement) : ReplayActs.Act =
    let attempt (act: JsonElement) = act.GetProperty("attempt").GetInt32()

    match tryProperty "begin" e, tryProperty "complete" e with
    | Some act, _ ->
        ReplayActs.Act.Begin(
            attempt act,
            {
                Digest = ReplayDigest.compute (text "call" act) [||]
                WhileInFlight =
                    match text "whileInFlight" act with
                    | "wait" -> ReplayInFlight.Wait
                    | "refuse" -> ReplayInFlight.Refuse
                    | other -> failwithf "nothing to be told while in flight is %s" other
                AttemptTime = milliseconds "attemptTime" act
                WhenOverdue =
                    let choice = act.GetProperty "whenOverdue"

                    if choice.ValueKind = JsonValueKind.Object then
                        ReplayOverdue.OutcomeUnknown(milliseconds "outcomeUnknownFor" choice)
                    else
                        match choice.GetString() with
                        | "runAgain" -> ReplayOverdue.RunAgain
                        | other -> failwithf "no choice for an overdue attempt is %s" other
            }
        )
    | _, Some act -> ReplayActs.Act.Complete(attempt act, text "reply" act, milliseconds "keepFor" act)
    | _ -> ReplayActs.Act.Abandon(attempt (e.GetProperty "abandon"))

let private replayAnswer (e: JsonElement) : ReplayActs.Answer =
    let begun = ReplayActs.Answer.Begun

    if e.ValueKind = JsonValueKind.Object then
        match tryProperty "run" e with
        | Some number -> begun (ReplayOutcome.Run(ReplayActs.attempt (number.GetInt32())))
        | None -> begun (ReplayOutcome.Reply(text "reply" e))
    else
        match e.GetString() with
        | "wait" -> begun ReplayOutcome.Wait
        | "inFlight" -> begun ReplayOutcome.InFlight
        | "outcomeUnknown" -> begun ReplayOutcome.OutcomeUnknown
        | "otherCall" -> begun ReplayOutcome.OtherCall
        | "held" -> ReplayActs.Answer.Hold ReplayHold.Held
        | "notHeld" -> ReplayActs.Answer.Hold ReplayHold.NotHeld
        | other -> failwithf "no answer is %s" other

let replays: Lazy<ReplayVector list> =
    lazy
        (let start = DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)

         vectors "replays.json"
         |> List.map (fun e -> {
             Name = text "name" e
             Acts =
                 items "acts" e
                 |> List.map (fun act ->
                     let part (name: string) (otherwise: string) =
                         tryProperty name act
                         |> Option.map _.GetString()
                         |> Option.defaultValue otherwise

                     {
                         Id = ReplayActs.idOf (part "scope" "ann") (part "key" "k-1")
                         Now = start + milliseconds "at" act
                         Act = replayAct act
                     },
                     replayAnswer (act.GetProperty "answer"))
         }))

type ReplayDigestVector = {
    Called: string
    Arguments: byte[]
    Digest: string
}

let replayDigests: Lazy<ReplayDigestVector list> =
    lazy
        (vectors "replay-digests.json"
         |> List.map (fun e -> {
             Called = text "called" e
             Arguments = Convert.FromHexString(text "arguments" e)
             Digest = text "digest" e
         }))

/// Each text, and whether it is a key.
let replayKeys: Lazy<(string * bool) list> =
    lazy
        (vectors "replay-keys.json"
         |> List.map (fun e -> text "text" e, isTrue "isKey" e))
