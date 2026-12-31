# The proof leg

Four files are a model in F\* of what `Fuaran.Route` decides. `RouteModel.fst` has patterns and their text form, paths,
rows, the overlap check, validation and the answer to a request; `DecisionModel.fst` the head step, the admission step
and the order of the stages; `ReplayModel.fst` the replay record and the change each act makes to it; and
`BodyModel.fst` what the reader of a body hands on under a limit. The rest of serving, its time limit and its one end,
is tested and not modelled. What is proved about each is in the `Theorems` file of the same name. What each claim says,
and what it does not, is in [`../proofs.json`](../proofs.json).

`pwsh ./proofs/check.ps1` runs the leg, and `pwsh ./run.ps1` runs it as its last stage. `proofs-kit.json` pins one
release asset of the Fuaran.Core proof kit by SHA-256. The leg verifies the asset, unpacks it under `.kit/`, installs
the prover it pins under `.fstar/`, and then:

1. checks all eight files from a cold cache, every query three times, with no `admit` and no `assume`;
2. extracts the four models to F#, holds `oracle/` to the result byte for byte, and builds it as generated;
3. runs five test families: `Proofs.Oracle`, `Proofs.Decision`, `Proofs.Replay` and `Proofs.Serve`, which compare the
   oracle with the shipped library, and `Proofs.Ladder`, which holds `proofs.json` to the tree.

`-Runs 3 -Strict` is what CI runs. `-KitAsset <file>` takes the kit from a local file, checked all the same.

To change the model, edit it, run `pwsh ./proofs/check.ps1 -Extract`, and commit the model and `oracle/` together. A
new lemma needs a row of `proofs.json` that names it. `pwsh ./run.ps1 -SkipProofs` runs everything else.
