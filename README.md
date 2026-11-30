# Cinnabar Language

<img align="left" src="https://github.com/kilnware-dev/kilnware/blob/main/assets/logo.svg?raw=true" alt="Cinnabar Language Logo" width="210" hspace="20" vspace="6">Hello! So happy to have you here. This is my first specification and language and my first attempt at designing a language at this scale. I would be extremely happy if you gave me any feedback on literally anything. The spec is also my first LaTeX document.
<br clear="both" />
## Overview
Cinnabar is a statically typed language compiled, general purpose programming language with a focus on applications and games. It supports low level operation such as direct pointer manipulation and raw memory allocation.

The goal with Cinnabar is to fix C++'s decades of baggage. There should be a single way to initialize a variable. There should not be a most vexing parse. I aim to improve the bad defaults by making functions nodiscard by default, and requiring an implicit keyword, instead of explicit.

There is also no implicit copying, implicit referencing unless you define it. Cinnabar also gives you access to some language facilities that are genuinely missing from C++. Such as `abandon $foo`

This syntax allows for the suppression of the destructor, which allows for some things C++ only gets through optimization to be direct language features.


My compiler follows a front-end/middle-end/back-end architecture. By default the back-end is LLVM, although this may be customizable in the future.


## Highlights
- explicit relocate operator $
- everything implicit is always opt-in, rather than opt-out
- everything is \[\[nodiscard\]\]
- suppress operators with `abandon $foo`
- "simple code oriented" rather than object or data oriented

## Contents

| Path        | Description                                                                         |
| ----------- | ----------------------------------------------------------------------------------- |
| /docs/guide | a written, well, guide on cinnabar. it is further developed than the specification. |
| /docs/spec  | the entire LaTeX Specification, run `main.tex`                                      |

## Planned but not designed bits of the language
I read about this in another language proposal, which is the [kov](https://github.com/wube/kov}{kov) language. In these documents Kovarex proposes having a persistent compiler. I fell in love with this idea and have been thinking about it a ton. But until now, I can't figure out how to write such a compiler.

## How AI is used in this project
I started this project using very little AI. But I don't think that is what I want to do anymore. I will use agentic coding sometimes, but importantly, I will reimplement everything AI writes. So I learn. The spec will still be written by me. But the implementation will not be entirely.

