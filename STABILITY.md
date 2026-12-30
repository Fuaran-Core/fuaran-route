# Stability

The version record of `Fuaran.Route`, newest first. The package ships at the `<Version>` in `Directory.Build.props`.

## How a change moves the version

The public surface is every public type, field, case and function, and every rule of `spec/SPECIFICATION.md`: the
pattern language, which row answers, and which surfaces are refused.

- **A new case on a union, or a new field on a record, is breaking**: it breaks a match that was complete, or a
  construction. While the version is `0.x` a breaking change moves the minor version.
- **A change to which row answers a request, or to whether a surface is valid, is breaking**, whatever it does to the
  types.
- **A new function or module** is additive.
- **A fix** that brings the code to what the specification already says moves the patch version.

A version that has not been tagged is a draft slot: additive work joins it without moving the number.

## 0.1.0

A draft: neither tagged nor published. The first version.

- The pattern language: `Capture`, `Segment`, `Pattern`, its text form (`Pattern.read`, `Pattern.write`) and its
  defects (`Pattern.defects`).
- The row: `Method`, `Match`, `Kind` with `Kind.classOf` and `Kind.caseRule`, `Requirement`, `Limits`, `Exposure`.
- The surface: `Surface.validate` to a `ValidatedSurface` or every `Refusal`, and `Surface.find`.
- The specification and the corpus.
- The model and its theorems, with `proofs.json` stating what is proved, tested and assumed.

It depends on `FSharp.Core` alone.
