# Cinnabar Specification

The specification is written in LaTeX. main.tex assembles the language, project, and compiler-interface clauses; cinnabar-spec.sty defines the document typography and reusable provision, example, open-item, and code-block commands.

Build the PDF outside the repository. In PowerShell, from this directory:

    $outdir = Join-Path $env:TEMP 'cinnabar-spec'
    New-Item -ItemType Directory -Force $outdir | Out-Null
    latexmk -pdf -interaction=nonstopmode -halt-on-error "-outdir=$outdir" main.tex

The output is written to the system temporary directory.