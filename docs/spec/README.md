# Cinnabar Language Specification

The specification is written in LaTeX. `main.tex` assembles the clauses, and `cinnabar-spec.sty` defines the document’s typography and reusable provision, example, open-item, and code-block commands.

To build the PDF from this directory, install a TeX Live distribution with `latexmk`, then run:

```sh
latexmk -pdf -interaction=nonstopmode -halt-on-error -outdir=.build main.tex
```

The command writes the rendered PDF and intermediate files to `.build/`. `main.pdf` is the checked-in rendered copy; after changing the specification, update it from `.build/main.pdf`.

## Handoff (2026-12-09)

Current work is on branch `codex/aster` at commit `1bee4ba` (`docs(spec): resolve four audit findings`). The reviewed specification edits and updated PDF are pushed; the working tree was clean before this handoff update.

Four reported issues are resolved:

- Mutable member calls accept primary-expression receivers; other receiver expressions, including chained or indexed receivers, must be parenthesized.
- The module example now refers to the source-directive productions. Path resolution, export declaration grammar, and member-file imports remain open.
- Constraint equivalence determines whether otherwise-identical declarations are redeclarations or distinct overloads. A decidable implication/equivalence policy for arbitrary predicates remains open.
- Recursive concept checks short-circuit only when the concept declaration, semantic type arguments, and lookup environment all recur. Different substitutions are evaluated separately.

The remaining reported issue is reachability for compile-time conditions and nonterminating loops. No reachability edits have been made. The critical reviewer considered a literal-Boolean rule for `if` and loop conditions coherent, with true-condition loops exiting normally only through a reachable `break`. The reviewer also recommended keeping switch selector and no-match-path reachability explicitly open, including pruning based on known selectors or selector-domain coverage. A revised, exact proposal still needs pre-write review before any specification edit. Ordinary switch-case fallthrough remains allowed.

The PDF compiled successfully after the four fixes. To continue, finish and pre-review the reachability wording, update `sections/04-expressions.tex` and `sections/05-declarations-and-statements.tex` if approved, rebuild `main.pdf`, then commit and push.
