# Cinnabar

Cinnabar is a statically typed systems programming language for native applications, games, and libraries. It is designed to give programmers the control of C++ while reconsidering its defaults and making the behavior of code easier to reason about.

## Example

```cinnabar
include <std>;
import <std>;

fn main(i32 argc, char** argv) -> i32 {
    i32 value = 42;
    std::println(std::out, f"Value: {value}");
    return 0;
}
```

## Language design

- **Explicit mutation and relocation.** The `@` and `$` operators make changes to an object's state and transfers of destruction responsibility visible at the call site.
- **Deterministic object lifetimes.** Construction, destruction, and storage are distinct parts of the language's object model.
- **Explicit results.** Function results must be used unless discarding them is expressly permitted. Typed failure outcomes are part of function interfaces.
- **Compile-time programming.** Generic programming and metaprogramming are language features.
- **Native interoperability.** Cinnabar supports C interoperability and direct control over memory and storage.

## Memory safety

Cinnabar aims to establish memory safety without sacrificing low-level control. Its developing proof system verifies properties such as object lifetime, bounds, initialization, and allocation ownership at compile time. The goal is to require verified memory access or explicit runtime checks.

The verifier is under active development. General memory safety is not yet guaranteed.

## Toolchain and documentation

- [Crucible](https://github.com/kilnware-dev/Crucible) — the Cinnabar compiler.
- [Language specification](https://github.com/kilnware-dev/Cinnabar/tree/main/docs/spec) — the working language specification.
- [Programming guide](https://github.com/kilnware-dev/Cinnabar/tree/main/docs/guide) — an introduction to the language, currently under development.
- [Visual Studio extension](https://github.com/kilnware-dev/Cinnabar/tree/main/tools/cinnabar-vsix) — language services for Cinnabar.
- [Kate integration](tools/cinnabar-kate) - syntax highlighting and Crucible language services for Linux.

Cinnabar and its toolchain are in active development.
