// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.Route.Testing

open System
open Fuaran.Route

/// A caller a test knows, and what the stages answer for it.
type TestCaller<'principal, 'scope, 'requirement> = {
    Principal: 'principal
    /// The scope it has on every row.
    Scope: 'scope
    Admit: 'requirement -> Admittance
}

/// Stages for a test. An application's own stages are what a test of its access needs.
[<RequireQualifiedAccess>]
module TestStages =

    /// Stages that answer from a table: each caller beside the whole content of the `Authorization` line that names it.
    /// A request with no such line is nobody's, and any other content is a credential that is not good. No request comes
    /// from another site, and the flood limit is never reached: a test that is about either puts its own function there.
    ///
    /// It raises where two callers have one line or are one principal.
    let ofTable
        (callers: (string * TestCaller<'principal, 'scope, 'requirement>) list)
        : Stages<'principal, 'scope, 'requirement> =
        let areDistinct (part: string * TestCaller<'principal, 'scope, 'requirement> -> 'part) =
            (List.distinctBy part callers).Length = callers.Length

        if not (areDistinct fst && areDistinct (fun (_, caller) -> caller.Principal)) then
            invalidArg (nameof callers) "two callers have one Authorization line, or are one principal"

        let callerOf principal =
            callers
            |> List.map snd
            |> List.find (fun caller -> caller.Principal = principal)

        let identify (head: RequestHead) =
            let presented =
                head.Headers
                |> List.filter (fun header ->
                    String.Equals(header.Field, "Authorization", StringComparison.OrdinalIgnoreCase))
                |> List.map _.Content

            match presented with
            | [] -> Identity.Anonymous
            | [ line ] ->
                callers
                |> List.tryFind (fst >> (=) line)
                |> Option.map (fun (_, caller) -> Identity.Identified caller.Principal)
                |> Option.defaultValue Identity.Refused
            | _ -> Identity.Refused

        {
            Identify = fun head -> async.Return(identify head)
            IsCrossSite = fun _ -> async.Return false
            Narrow = fun principal _ -> async.Return (callerOf principal).Scope
            Admit = fun principal _ requirement -> async.Return((callerOf principal).Admit requirement)
            IsWithinFloodLimit = fun _ _ _ _ -> async.Return true
        }

/// What an application supplies to have requests served, for a test that has nothing to say of it but the stages.
[<RequireQualifiedAccess>]
module TestHost =

    /// A host that declares this one name and has these stages. A row takes 100 header lines of 8192 characters. An
    /// approval is answered 202 with no body, records are dropped, the time is the system's, and what a handler or a stage
    /// raises is written to the standard error, since the client is told only that the request failed.
    let create
        (name: string)
        (stages: Stages<'principal, 'scope, 'requirement>)
        : ServeHost<'principal, 'scope, 'requirement> =
        let limit = { Fields = 100u; Characters = 8192u }

        {
            Rules = {
                Hosts = [ name ]
                Headers = {
                    Api = limit
                    Page = limit
                    Asset = limit
                    Inbound = limit
                }
                DevelopmentBuild = false
            }
            Stages = stages
            AskApproval =
                fun _ ->
                    async.Return {
                        Status = 202
                        Headers = []
                        Body = ResponseBody.Whole ReadOnlyMemory.Empty
                    }
            Record = fun _ -> async.Return()
            Failed = fun why -> async { eprintfn "a request failed: %O" why }
            Time = TimeProvider.System
        }
