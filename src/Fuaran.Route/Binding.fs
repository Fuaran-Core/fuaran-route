// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

namespace Fuaran.Route

open System
open System.Collections.Generic

/// What form a handler has. It is kept as data and changes nothing about how a request is served.
[<RequireQualifiedAccess>]
type HandlerForm =
    /// A function over values the application gave types to.
    | Typed
    /// A program held as data.
    | Program
    /// A function written by hand against the request.
    | Raw

/// What serves the requests of one row. It takes an admission, so it cannot be called for a request no decision
/// admitted, and the body, which it need not read.
type RowHandler<'principal, 'scope, 'requirement> =
    Admission<'principal, 'scope, 'requirement> -> RequestBody -> Async<Response>

/// Whether the body of an inbound request is what its sender sent: a signature over the bytes, as a rule. It is given
/// every byte of the body. It answers true for a body it verified, and for no other.
type BodyVerifier<'principal, 'scope, 'requirement> =
    Admission<'principal, 'scope, 'requirement> -> ReadOnlyMemory<byte> -> Async<bool>

/// A row, named by its kind, and the handler that serves it. No two rows of a valid surface have one kind.
[<Sealed>]
type RowBinding<'principal, 'scope, 'requirement>
    internal
    (
        row: Kind,
        form: HandlerForm,
        verifier: BodyVerifier<'principal, 'scope, 'requirement> option,
        handler: RowHandler<'principal, 'scope, 'requirement>
    ) =

    /// The kind of the row that is bound.
    member _.Row = row
    member _.Form = form
    member _.HasVerifier = verifier.IsSome
    member internal _.Verifier = verifier
    member internal _.Handler = handler

[<RequireQualifiedAccess>]
module RowBinding =

    /// Bind the row of this kind to a handler.
    let create
        (form: HandlerForm)
        (row: Kind)
        (handler: RowHandler<'principal, 'scope, 'requirement>)
        : RowBinding<'principal, 'scope, 'requirement> =
        RowBinding(row, form, None, handler)

    /// Bind an inbound row to a handler and to the verifier that is asked before it.
    let inbound
        (form: HandlerForm)
        (row: Kind)
        (verifier: BodyVerifier<'principal, 'scope, 'requirement>)
        (handler: RowHandler<'principal, 'scope, 'requirement>)
        : RowBinding<'principal, 'scope, 'requirement> =
        RowBinding(row, form, Some verifier, handler)

/// Why bindings do not fit a surface. Each names a row of the surface, or a binding, by position from 0.
[<RequireQualifiedAccess>]
type BindingFault =
    /// No binding names the row.
    | NoHandler of row: int
    /// The binding names no row of the surface.
    | NoSuchRow of binding: int
    /// The binding is of an inbound row and has no verifier.
    | NoVerifier of binding: int
    /// The binding has a verifier, and is of a row that is not inbound.
    | VerifierNotInbound of binding: int
    /// An earlier binding names the same row. The first that does is named first.
    | SecondHandler of binding: int * other: int

/// A valid surface with a handler for every row. Only `ServedSurface.bind` makes one, and only one can be served.
[<Sealed>]
type ServedSurface<'principal, 'scope, 'requirement>
    internal (surface: ValidatedSurface<'requirement>, bindings: RowBinding<'principal, 'scope, 'requirement> list) =

    let byRow =
        Dictionary(bindings |> Seq.map (fun binding -> KeyValuePair(binding.Row, binding)), HashIdentity.Structural)

    member internal _.Surface = surface

    /// The binding of each row, in the order of the rows.
    member _.Bindings = surface.Surface.Rows |> List.map (fun row -> byRow.[row.Kind])

    member internal _.BindingOf(row: Row<'requirement>) = byRow.[row.Kind]

[<RequireQualifiedAccess>]
module ServedSurface =

    /// Every fault: the rows no binding names, by row; then what is wrong with each binding, by binding; then the
    /// bindings that name a row an earlier one named. There is no early exit.
    let private faults
        (surface: ValidatedSurface<'requirement>)
        (bindings: RowBinding<'principal, 'scope, 'requirement> list)
        : BindingFault list =
        let isOfARow (binding: RowBinding<'principal, 'scope, 'requirement>) =
            surface.Surface.Rows |> List.exists (fun row -> row.Kind = binding.Row)

        [
            for i, row in List.indexed surface.Surface.Rows do
                if not (bindings |> List.exists (fun binding -> binding.Row = row.Kind)) then
                    BindingFault.NoHandler i

            for i, binding in List.indexed bindings do
                if not (isOfARow binding) then
                    BindingFault.NoSuchRow i

                match binding.Row.IsInbound, binding.HasVerifier with
                | true, false -> BindingFault.NoVerifier i
                | false, true -> BindingFault.VerifierNotInbound i
                | _ -> ()

            for i, binding in List.indexed bindings do
                let first = bindings |> List.findIndex (fun other -> other.Row = binding.Row)

                if first < i && isOfARow binding then
                    BindingFault.SecondHandler(first, i)
        ]

    /// Bind every row of a surface to its handler: a surface that can be served, or every fault.
    let bind
        (surface: ValidatedSurface<'requirement>)
        (bindings: RowBinding<'principal, 'scope, 'requirement> list)
        : Result<ServedSurface<'principal, 'scope, 'requirement>, BindingFault list> =
        match faults surface bindings with
        | [] -> Ok(ServedSurface(surface, bindings))
        | found -> Error found
