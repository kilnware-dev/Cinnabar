# Cinnabar Specification Change Report

**Status:** Revised working draft. This report separates confirmed design decisions and consistency edits from questions that still need a design decision.

## 1. Substantive changes

| Area | Clauses | Change |
|---|---|---|
| Explicitly unsafe model | 4.1 Conformance | States that Cinnabar gives no general memory-safety guarantee and that implementations need not prove or detect every execution-requirement violation. |
| Direct relocation and joins | 6.5.8, 7.8.1 | Direct relocation transfers responsibility from the identity and updates its state statically. Reachable paths at a join must agree; disagreement is ill-formed even when the identity is never named later. The reason is the differing observable destruction obligation. The rule does not require the same chronological destruction time across separate executions. |
| Indirect relocation | 6.5.8, 7.8, 7.8.1 | Keeps relocation through ordinary references and pointers available. Acquisition is specified when the object has no responsibility bearer. Transfer from an arbitrary existing bearer remains open because requiring it would imply runtime owner discovery. The acquisition-only/UB boundary is recorded as a proposal, not adopted. |
| Default and user-defined move | 6.5.5 | States destructive physical relocation as the default move-construction mechanism: the destination receives the source value, the source lifetime and occupancy end, responsibility is discharged, and the source destructor does not run. Selection and user-defined move effects are explicitly open, including disabling move construction. |
| Abandonment and subobjects | 6.5.5, 6.5.7, 9.4 | Separates abandonment from default physical relocation. Abandonment ends only the designated object; it does not destroy or end the lifetime of live subobjects. They retain occupancy and can be managed independently once every enclosing object has ended its lifetime. Storage reuse waits until surviving occupants have ended occupancy. |
| Addresses and pointers | 6.5.14, 7.9 | Defines pointers as address values and pointer equality as address comparison, distinct from object identity. Construction does not mutate its storage pointer. Whether a pointer to that address subsequently designates the constructed or replacement object is left open. |
| Constructor failures | 6.5.4, 8.1, 9.6 | Adds multiple distinct payload types to constructor annotations; duplicate declared types are ill-formed, while multiple raise sites of one type are permitted. Failures from nested base, member, array-element, and other construction during a constructor propagate automatically through enclosing construction. Effective failure sets are the union of direct declarations and nested constructor failure sets. |
| Construction failure destinations | 6.5.4, 7.9, 7.10.3 | Clarifies that failure establishes no object and that the destination becomes reusable after cleanup, subject to remaining occupancy. A failed object cannot be treated as a successful construction result. Destination selection and recovery initialization remain open. |
| Type-selected function alternatives | 8.2, 9.5 | Keeps alternatives identified by distinct types. Returning a temporary reference selects an object-valued alternative by the designated object type; the temporary-reference type is not an alternative. |
| Move-only result payloads | 7.10 | Adds an open item: dispatch must initialize move-only payloads without copying, but current relocation rules prohibit moving a payload while its union remains alive. The report leaves open whether abandonment plus existing relocation suffices or another destination rule is required. |
| Temporary-reference cleanup | 7.2, 7.3, 9.2 | Orders responsibility-bearing temporary-reference expiration by reverse creation order; temporary-reference parameters bind in parameter order and expire in reverse binding order. This is distinct from reverse object-construction order. Adds the `consume($b, $a)` example. |
| Valueless dispatch | 9.7 | Adds `yield;` for a dispatch expression with result type `void`. |

## 2. Contradictions and inconsistencies resolved

- A C++-style unconditional owner update through an arbitrary pointer was inconsistent with the no-runtime-tracking design. The spec now states the no-bearer acquisition case and leaves the existing-bearer case open.
- Recursive abandonment of ordinary subobjects contradicted the intended array extraction use case. Abandoned arrays now leave live elements intact; default physical relocation retains its distinct recursive subobject behavior.
- A stale pointer prohibition conflicted with address-valued pointers. Pointer values and object identities are now distinguished, while post-construction object designation remains open.
- Single-payload constructor grammar conflicted with the intended multiple typed failures. The grammar and static duplicate-type rule now allow a distinct-type list and repeated raise sites.
- Constructor failures from subobjects previously lacked automatic composition. Nested construction failures now propagate through enclosing constructors without requiring repeated manual raises.
- `return $value` could not select an object-valued union alternative because the operand type is `T$`. Selection now uses the designated object type.
- The prior scope-join explanation did not explain why an unused identity still matters. The revised wording ties the rule to differing destruction responsibility and observable later behavior.

## 3. New or clarified execution requirements

- A runtime-determined relocation of a subobject whose enclosing object remains within its lifetime violates an execution requirement; if the enclosing live object is statically known, the program is ill-formed. A surviving subobject becomes independently relocatable only after all enclosing lifetimes have ended.
- An indirect relocation of an object with no responsibility bearer acquires responsibility. Whether attempting this when another bearer exists is undefined behavior remains a proposal and is not specified as settled.
- Reuse of failed-construction storage remains subject to occupancy by any surviving or overlapping object.
- Abandoning an enclosing object does not permit reuse of bytes still occupied by surviving subobjects.
- No new execution requirement requires implementations to discover aliases, track owners dynamically, or attach generation metadata to pointers.

## 4. Assumptions used

- The review’s explicit design direction that abandonment may leave array elements alive was treated as settled. The spec preserves their lifetimes, occupancy, and prior designations, and permits independent relocation once enclosing lifetimes have ended.
- Constructor failure sets compose by type union across nested construction. Repeated occurrences of a type in that inferred set are one type; only duplicates written in a constructor’s direct annotation are ill-formed.
- Previously obtained designations of surviving subobjects continue to designate those same objects while their lifetimes continue. Obtaining a designation after abandonment remains subject to the pointer rules.
- Return from `T$` selects `T` only when `T` is an object-valued alternative and initializes it under ordinary move-construction rules.

## 5. Remaining design questions

1. **Indirect transfer from an existing bearer.** Should indirect relocation be defined only when responsibility is unassigned, with violating attempts undefined, or may a statically identifiable alias transfer responsibility? The spec must not let definedness depend on the optimizer’s alias analysis. The same issue applies to explicit destruction and indirect abandonment.
2. **Pointer after construction and reuse.** Should dereference of an address-valued pointer resolve the currently live compatible object at that address, including a replacement, or should object designation require the `new` result or another explicit operation? No pointer variable is changed by construction either way.
3. **User-defined move construction.** Define selection relative to default move, the `T$` source parameter, source/destination lifetime effects, source destruction, responsibility transfer, move-construction failure, and a syntax or rule that makes move unavailable.
4. **Move-only tagged-union payloads.** Decide whether dispatch abandons a temporary union before relocating the selected payload into its destination, or whether destination initialization needs another rule. Resolve both abbreviated dispatch and `yield $value`.
5. **Constructor-failure destination recovery.** Specify the destination for ordinary construction contexts, destination availability after cleanup, whether a recovery `yield` initializes that destination directly or a separate result object, and the behavior of an unhandled failure.
6. **Failure payload storage.** Specify how a payload sourced from constructor-local storage survives cleanup without an object registry or hidden ownership tracking.
7. **Cross-unit failure-set representation.** Define how effective constructor failure sets are represented and checked across compilation units.
8. **Post-abandonment designations.** The current rule preserves designations obtained before abandonment. Rules for forming new designations from an address after abandonment depend on the pointer decision above.

## 6. Implementation considerations

Direct relocation and control-flow joins can be implemented with compile-time binding state. The principal implementation risk remains indirect responsibility transfer: automatically finding an arbitrary bearer would require alias tracking, hidden ownership state, or pointer metadata. The spec deliberately does not require those mechanisms and leaves the legal source boundary open for a design decision.

Address-based pointer equality does not require generation counters or fat pointers. If pointer use after construction resolves the current object at an address, that rule can be abstract and need not alter runtime representation. Abandoned arrays require the implementation and standard library to respect the continued occupancy and independent lifetime of their elements.

Automatic nested constructor-failure propagation needs compile-time composition of effective failure types and reverse cleanup of successfully constructed subobjects. It does not require exception-style runtime ownership tracking.

## 7. Examples of the revised semantics

```cpp
Foo x;
consume($x);       // Direct relocation; x is statically relocated.
```

```cpp
Foo x;
if (condition) {
    consume($x);
}
foo();              // Ill-formed: incoming direct-relocation states disagree.
```

```cpp
Foo items[2];
Foo* first = &items[0];
Foo* second = &items[1];
abandon $items;
discard $*first;
discard $*second;   // Elements survive and can be managed independently.
```

```cpp
fn Foo(mut this) ! Error {
    if (condition1) raise Error();
    if (condition2) raise Error(); // Repeated raise type is allowed.
}
```

```cpp
fn make() -> Foo | Error {
    Foo value = Foo();
    return $value;  // Foo$ selects the Foo alternative by designated type.
}
```

```cpp
Foo a;
Foo b;
consume($b, $a);    // Assuming Foo$ parameters: a expires before b.
```

The sequence below remains open because the pointer-to-object designation rule is not decided:

```cpp
new Foo() @ ptr;
consume($*ptr);
discard $*ptr;
new Foo() @ ptr;
```
