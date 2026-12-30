# The proof leg

`RouteModel.fst` and `DecisionModel.fst` are a model in F\* of the whole of `Fuaran.Route`: the first has patterns and
their text form, paths, rows, the overlap check, validation and the answer to a request, and the second the head step,
the admission step and the order of the stages. `RouteTheorems.fst` and `DecisionTheorems.fst` hold what is proved
about them. What each claim says, and what it does not, is in [`../proofs.json`](../proofs.json).

`pwsh ./proofs/check.ps1` runs the leg, and `pwsh ./run.ps1` runs it as its last stage. `proofs-kit.json` pins one
release asset of the Fuaran.Core proof kit by SHA-256. The leg verifies the asset, unpacks it under `.kit/`, installs
the prover it pins under `.fstar/`, and then:

1. checks all four files from a cold cache, every query three times, with no `admit` and no `assume`;
2. extracts the two models to F#, holds `oracle/` to the result byte for byte, and builds it as generated;
3. runs three test families: `Proofs.Oracle` and `Proofs.Decision`, which compare the oracle with the shipped library,
   and `Proofs.Ladder`, which holds `proofs.json` to the tree.

`-Runs 3 -Strict` is what CI runs. `-KitAsset <file>` takes the kit from a local file, checked all the same.

To change the model, edit it, run `pwsh ./proofs/check.ps1 -Extract`, and commit the model and `oracle/` together. A
new lemma needs a row of `proofs.json` that names it. `pwsh ./run.ps1 -SkipProofs` runs everything else.
