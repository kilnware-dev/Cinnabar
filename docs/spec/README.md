# Cinnabar Language Specification

The specification is written in LaTeX. `main.tex` assembles the clauses, and `cinnabar-spec.sty` defines the document’s typography and reusable provision, example, open-item, and code-block commands.

To build the PDF from this directory, install a TeX Live distribution with `latexmk`, then run:

```sh
latexmk -pdf -interaction=nonstopmode -halt-on-error "-outdir=.build" main.tex
```

The command writes the PDF to `.build/main.pdf`. Git ignores `.build/` and its intermediate files.
