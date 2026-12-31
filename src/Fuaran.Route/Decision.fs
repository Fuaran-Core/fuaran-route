// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.Route

/// What the identify stage answers.
[<RequireQualifiedAccess>]
type Identity<'principal> =
    /// The request is this principal's.
    | Identified of 'principal
    /// The request presented nothing, or nothing the application reads as a claim to be somebody.
    | Anonymous
    /// What the request presented is not good. A row that needs somebody refuses it. A public row answers it as
    /// `Anonymous`.
    | Refused

/// What the admit stage answers.
[<RequireQualifiedAccess>]
type Admittance =
    | Admitted
    | NeedsApproval
    | Refused

/// Who a request is from. An anonymous caller has no principal, so it has no grant to narrow and no scope.
[<RequireQualifiedAccess>]
type Caller<'principal, 'scope> =
    | Anonymous
    | Identified of principal: 'principal * scope: 'scope

/// What the host supplies: what each stage looks up. It cannot say when a stage is asked, or whether: the order is
/// the library's. A function may read a store. One that raises, raises out of the decision, and nothing is served.
type Stages<'principal, 'scope, 'requirement> = {
    /// Who the request is from, by what it presents.
    Identify: RequestHead -> Async<Identity<'principal>>
    /// Whether the request came from a site other than those the application trusts to call it.
    IsCrossSite: RequestHead -> Async<bool>
    /// The scope a principal has on this row. It is within what the principal is granted: that is this function's
    /// contract, and nothing here can check it.
    Narrow: 'principal -> Row<'requirement> -> Async<'scope>
    /// Whether a principal, with the scope `Narrow` answered, meets the row's requirement.
    Admit: 'principal -> 'scope -> 'requirement -> Async<Admittance>
    /// Count the request against the row's flood limit, and say whether the caller is still within it.
    IsWithinFloodLimit: RequestHead -> Caller<'principal, 'scope> -> Row<'requirement> -> FloodLimit -> Async<bool>
}

/// That a request was admitted: who it is from, with what scope, and what was matched. Only the admission step makes
/// one, and it has no public constructor, so holding one is evidence of a decision.
[<Sealed>]
type Admission<'principal, 'scope, 'requirement>
    internal (caller: Caller<'principal, 'scope>, matched: MatchedRequest<'requirement>) =

    member _.Caller = caller

    /// The request that was admitted, with the row that matched it.
    member _.Matched = matched

/// What has to be approved before a request is served. It is a statement and admits nothing.
type Approval<'principal, 'scope, 'requirement> = {
    Principal: 'principal
    Scope: 'scope
    Requirement: 'requirement
    Matched: MatchedRequest<'requirement>
}

/// What the decision answers.
[<RequireQualifiedAccess>]
type Verdict<'principal, 'scope, 'requirement> =
    | Serve of Admission<'principal, 'scope, 'requirement>
    | NeedsApproval of Approval<'principal, 'scope, 'requirement>
    | Refused of Refused

/// What serves a row, where an application matches the verdict and calls it. It takes an admission, so it cannot be
/// called for a request no decision admitted. A handler of a `ServedSurface` is a `RowHandler`, which takes one too.
type RouteHandler<'principal, 'scope, 'requirement, 'answer> =
    delegate of Admission<'principal, 'scope, 'requirement> -> Async<'answer>

/// The next thing to ask the host, and what follows from each answer.
[<RequireQualifiedAccess>]
type internal Next<'principal, 'scope, 'requirement> =
    | Identify of (Identity<'principal> -> Next<'principal, 'scope, 'requirement>)
    | IsCrossSite of (bool -> Next<'principal, 'scope, 'requirement>)
    | Narrow of 'principal * ('scope -> Next<'principal, 'scope, 'requirement>)
    | Admit of 'principal * 'scope * 'requirement * (Admittance -> Next<'principal, 'scope, 'requirement>)
    | IsWithinFloodLimit of Caller<'principal, 'scope> * FloodLimit * (bool -> Next<'principal, 'scope, 'requirement>)
    | Decided of Verdict<'principal, 'scope, 'requirement>

/// The order of the stages. It is pure, it is stated here once, and `Decision` asks what it says to ask.
module internal Order =

    let private refuse (matched: MatchedRequest<'requirement>) (reason: Reason) =
        Next.Decided(Verdict.Refused(Refused.by matched.Row reason))

    /// The flood limit, where the row has one; then the verdict that was waiting for it.
    let private flood (matched: MatchedRequest<'requirement>) caller waiting =
        match matched.Row.Limits.Flood with
        | None -> Next.Decided waiting
        | Some limit ->
            Next.IsWithinFloodLimit(
                caller,
                limit,
                fun within ->
                    if within then
                        Next.Decided waiting
                    else
                        refuse matched Reason.FloodLimitReached
            )

    /// The row's requirement. A public row has none to ask about, and an anonymous caller meets no other.
    let private admit (matched: MatchedRequest<'requirement>) caller =
        let serve () =
            flood matched caller (Verdict.Serve(Admission(caller, matched)))

        match matched.Row.Requirement, caller with
        | Requirement.Public _, _ -> serve ()
        | Requirement.Required _, Caller.Anonymous -> refuse matched Reason.NotIdentified
        | Requirement.Required requirement, Caller.Identified(principal, scope) ->
            Next.Admit(
                principal,
                scope,
                requirement,
                fun admittance ->
                    match admittance with
                    | Admittance.Admitted -> serve ()
                    | Admittance.NeedsApproval ->
                        // Counted first, so that approvals cannot be asked for without limit.
                        flood
                            matched
                            caller
                            (Verdict.NeedsApproval {
                                Principal = principal
                                Scope = scope
                                Requirement = requirement
                                Matched = matched
                            })
                    | Admittance.Refused -> refuse matched Reason.NotAdmitted
            )

    /// Narrowing, where there is a principal to narrow.
    let private narrow (matched: MatchedRequest<'requirement>) (principal: 'principal option) =
        match principal with
        | None -> admit matched Caller.Anonymous
        | Some principal -> Next.Narrow(principal, (fun scope -> admit matched (Caller.Identified(principal, scope))))

    /// The cross-site check, where the row's class calls for it.
    let private crossSite (matched: MatchedRequest<'requirement>) (principal: 'principal option) =
        if RouteClass.checksCrossSite (Kind.classOf matched.Row.Kind) matched.Method then
            Next.IsCrossSite(fun isCrossSite ->
                if isCrossSite then
                    refuse matched Reason.CrossSite
                else
                    narrow matched principal)
        else
            narrow matched principal

    /// The stages over a matched request: identify, the cross-site check, narrow, admit, the flood limit.
    let ofStages (matched: MatchedRequest<'requirement>) : Next<'principal, 'scope, 'requirement> =
        Next.Identify(fun identity ->
            match identity, matched.Row.Requirement with
            | Identity.Identified principal, _ -> crossSite matched (Some principal)
            | Identity.Refused, Requirement.Required _ -> refuse matched Reason.CredentialRefused
            // A caller can leave a bad credential out, so refusing one here would protect nothing.
            | Identity.Refused, Requirement.Public _
            | Identity.Anonymous, _ -> crossSite matched None)

/// The request decision, in two steps. The first reads the request alone, so a request it refuses costs no lookup. The
/// second asks the host's stages, in an order the host cannot change.
[<RequireQualifiedAccess>]
module Decision =

    /// The head step: the row that answers a request, with what its captures read, or a refusal. It reads the request
    /// and nothing else, it refuses a hostile target and never repairs one, and it answers for every request.
    let head
        (rules: HeadRules)
        (surface: ValidatedSurface<'requirement>)
        (request: RequestHead)
        : Result<MatchedRequest<'requirement>, Refused> =
        Head.step rules surface request |> Result.mapError snd

    /// The admission step: ask the stages in order and stop at the first refusal.
    let admit
        (stages: Stages<'principal, 'scope, 'requirement>)
        (matched: MatchedRequest<'requirement>)
        : Async<Verdict<'principal, 'scope, 'requirement>> =
        let request = matched.Request

        let rec ask next = async {
            match next with
            | Next.Decided verdict -> return verdict
            | Next.Identify answered ->
                let! identity = stages.Identify request
                return! ask (answered identity)
            | Next.IsCrossSite answered ->
                let! isCrossSite = stages.IsCrossSite request
                return! ask (answered isCrossSite)
            | Next.Narrow(principal, answered) ->
                let! scope = stages.Narrow principal matched.Row
                return! ask (answered scope)
            | Next.Admit(principal, scope, requirement, answered) ->
                let! admittance = stages.Admit principal scope requirement
                return! ask (answered admittance)
            | Next.IsWithinFloodLimit(caller, limit, answered) ->
                let! within = stages.IsWithinFloodLimit request caller matched.Row limit
                return! ask (answered within)
        }

        ask (Order.ofStages matched)

    /// Decide a request: the head step, and the admission step over what it matched.
    let decide
        (rules: HeadRules)
        (surface: ValidatedSurface<'requirement>)
        (stages: Stages<'principal, 'scope, 'requirement>)
        (request: RequestHead)
        : Async<Verdict<'principal, 'scope, 'requirement>> =
        match head rules surface request with
        | Error refused -> async.Return(Verdict.Refused refused)
        | Ok matched -> admit stages matched
