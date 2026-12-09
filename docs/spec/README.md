# Cinnabar Language Specification

The specification is written in LaTeX. `main.tex` assembles the clauses, and `cinnabar-spec.sty` defines the document’s typography and reusable provision, example, open-item, and code-block commands.

To build the PDF from this directory, install a TeX Live distribution with `latexmk`, then run:

```sh
latexmk -pdf -interaction=nonstopmode -halt-on-error -outdir=.build main.tex
```

The command writes the rendered PDF and intermediate files to `.build/`. `main.pdf` is the checked-in rendered copy; after changing the specification, update it from `.build/main.pdf`.
