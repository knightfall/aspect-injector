# AI_EA05 - Around advice copies by-reference arguments

The weaver reports this warning once for a method when it has by-reference
parameters and any `Around` advice on it requires the array-based wrapper.

Each `ref` or `out` parameter gets separate storage. The wrapper copies
results back on normal return. Two parameters that refer to the same variable
can disagree, an event handler can see the old field value, and a write can
be lost if the call throws. An advice that intentionally edits the array can
still inspect and change those values.

## Preserving references

Use the [direct forwarding pattern](../advice.md#around-advice-and-by-reference-parameters)
in every `Around` advice on the method. The weaver recognizes direct calls to
`target(arguments)` and passes the references on the stack for those calls.

The weaver keeps the array-based wrapper when an advice reads or edits the
array separately, substitutes a different array, stores the delegate, or
chooses between delegates. It also keeps that wrapper for advice in another
module, virtual or synchronized advice, targets on value types, and methods
that return by reference.

If the advice must inspect the arguments and the method depends on live
references, consider `Before` or `After` advice on the method, or move the
`Around` advice to a method that calls it without exposing those references.
