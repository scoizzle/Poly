# Domain Execution Model — Developer's Guide

**Audience:** Developers extending the DomainModeling module or adding new effect/expression types.  
**Prerequisites:** [`src/Poly.Interpretation/README.md`](../../src/Poly.Interpretation/README.md), [`docs/CORE.md`](../CORE.md).  
**Corpus:** Lowering passes live under `src/Poly.DomainModeling/Lowering/`. Simulation is the interpreter host in `src/Poly.DomainModeling/Runtime/ModuleInstanceExecutor.cs` (the instance is the module dictionary). Policy evaluation runs through `ModuleInstanceExecutor.EvaluatePolicy` on the cached policy body → `Interpreter`; the CLR-subject wrapper `PolicyEvaluator` is test-only (`Poly.Tests/TestHelpers/`).

This document describes the execution model that bridges **domain concepts** (effects, policies, expressions) to **executable results** through the Syntax AST and VM pipeline. It is the missing layer between `Poly.DomainModeling` and the Interpretation system documented in this directory.

---

### Design Principle: Lowering is VM-ABI-Unaware

The lowering passes (`DomainExpressionLoweringPass`, `EffectLoweringPass`) produce Syntax AST that is **semantically faithful to the domain model** — not optimized or shaped for the VM's ABI. The Syntax AST is a general-purpose imperative IR (`Member`, `Constant`, `Assignment`, `Block`, `IfStatement`, ...). If the VM (or any consumer) cannot handle a form that the lowering pass emits, the fix goes in the consumer — not in the lowering pass.

**What this means in practice:**

| Concern | Belongs in |
|---------|-----------|
| What Syntax AST node represents an `AssignEffect` | **Lowering pass** (the domain model's semantics) |
| How to compile a `Member` node | **`DirectVmAbiEmitter`** (or any other consumer) |
| Whether a `Block` with zero expressions is valid | **Syntax AST** type system (all consumers must agree) |
| How to execute quantifiers and store-aware reads | **Lowering**: `any`/`all`/`none`/`count` become a `ForEachLoop` over the collection nav; `Rel exists` and to-one path-prefix become Notify-shaped Store reads (`ExistsRelated` / `GetRelatedOne`) that the VM invokes |
| Register allocation, frame layout, calling convention | **VM** — not the lowering pass |

The lowering pass should never produce `Constant(0L)` as a NOP placeholder because the VM needs a value to consume. If the Syntax AST's type system disallows certain shapes (e.g., empty `Block`), the fix is in the Syntax AST itself — not a workaround in lowering. If the VM's ABI requires a value where the domain has none, the VM handles that — not the lowering pass.

### Design Principle: Lower Like You'd Write C#

The lowering pass should emit Syntax AST that mirrors how a C# developer would express the same domain concept. The Syntax AST is already a C#-ish IR (`Member` for `.`, `Invoke` for `()`, `Assignment` for `=`, `IfStatement` for `if`, `Block` for `{}`). If the domain model has an effect that would be a method call in C#, lower it as `Member` + `Invoke`. If it would be a `foreach` loop, lower it as `ForEachLoop`.

| Domain concept | C# equivalent | Lowered to |
|----------------|---------------|------------|
| `PropertyAccess("Name")` | `entity.Name` | `Member(entity, "Name")` |
| `RelationshipNavigation("customer", PropertyAccess("Tier"))` | `entity.customer.Tier` | `Member(Member(entity, "customer"), "Tier")` |
| `AssignEffect(target, value)` | `target = value` | `Assignment(target, value)`; unique properties wrap `EnsureUnique` then assign |
| `ConditionalEffect(cond, then, else)` | `if (cond) { ... } else { ... }` | `IfStatement(cond, thenBlock, elseBlock?)` |
| `CompositeEffect(stmts)` | `{ stmt1; stmt2; }` | `Block(nodes)` |
| Self-invoke `InvokeActionEffect("Activate")` | `this.Activate()` | `Invoke(Member(This, "Activate"), args)` |
| Cross-entity invoke | `this.customer.Activate()` | `this.Rel.Action(args)` with a `DomainResult.Failure` linked-target guard |
| For-invoke | `foreach (var x in Rel) { x.Action(...); }` | Fail-fast `ForEachLoop` over a **OneToMany** collection nav |

When a domain concept cannot be expressed in the current Syntax AST (e.g. a collaborator the dictionary `This` cannot Member-read), bind a Notify-shaped instance method and lower to `Invoke(Member(This, job), …)` — same as `EnsureUnique` / `Create` / `ExistsRelated`. Unique assign and create / create-in bind Store that way. Do not emit a placeholder node as shipped meaning (§2d).

---

## 1. Pipeline Overview

```
┌──────────────────────────────────────────────────────────────────┐
│                      Domain Model Layer                          │
│                                                                  │
│  Policy   Effect   DomainExpression   module dictionary           │
│     │        │           │                    │                  │
│     ▼        ▼           ▼                    ▼                  │
│  ┌──────────────────────────────────────────────────────────┐    │
│  │                 Lowering Layer                            │    │
│  │  DomainExpressionLoweringPass   EffectLoweringPass       │    │
│  │  (DomainExpression → Syntax.Node)  (Effect → Syntax.Node)│    │
│  └─────────────────────┬────────────────────────────────────┘    │
│                        │                                         │
│                        ▼                                         │
│  ┌──────────────────────────────────────────────────────────┐    │
│  │              Syntax AST (Poly.AbstractSyntax.Nodes)                 │    │
│  │  65+ node types — Member, Constant, Assignment, Block,  │    │
│  │  IfStatement, Equal, Add, Invoke, Parameter, etc.       │    │
│  └──────────────────────────┬───────────────────────────────┘    │
│                             │                                    │
│                             ▼                                    │
│  ┌──────────────────────────────────────────────────────────┐    │
│  │        Interpretation System (Poly.Interpretation)       │    │
│  │  Interpreter.Compile → DirectVmAbiEmitter → VmProgram   │    │
│  │  Interpreter.Execute → VmState → ExecutionResult        │    │
│  └──────────────────────────────────────────────────────────┘    │
└──────────────────────────────────────────────────────────────────┘
```

Two distinct lowering passes produce Syntax AST nodes:

| Pass | Input | Output | Inherits |
|------|-------|--------|----------|
| `DomainExpressionLoweringPass` | `DomainExpression` tree | `LoweredExpression` (statements + variables + value node) | `DomainExpressionDispatch<LoweredExpression>` |
| `EffectLoweringPass` | `Effect` tree | `Syntax.Node` (never `null` for a shipped effect) | `EffectDispatch<Node?>` |

Both consume a `LoweringContext` that carries the current-instance `Subject`, the parameter map, and the rest of the shared lowering state (§6c).

---

## 2. One tree: session.Lower → Interpreter

All shipped effects **lower to Syntax AST on both runtime and emit**. `ExecuteStructured` / `EffectExecutor` / `LowerStageTransitions` / `PreprocessRuntimeKeyword` are gone.

`session.Lower` / `RuntimeAnalysisCache.GetOrLower` builds the module. Named invoke runs the entity method `Body` (same node `session.Emit` prints), rebound for dictionary `This`. Subscriptions and transition batches still call `LowerActionBody` at execute time. `EvaluatePolicy` still lowers the guard expression per call.

Create / create-in / unique on the **operation tree** are `this.Create` / `CreateIn` / `ProbeCreate` / `EnsureUnique` (flattened name/value pairs). C# `Stay.Create` / `CreateNav` are the **host bind** of those jobs inside generated factories — not a second action body.

### 2a. VM-Compiled Path (Lowering → Compile → Execute)

Every action effect list maps to Syntax AST, compiles via `Interpreter.CompileChecked`, and executes against the instance bag with Store bound.

| Effect | Lowered to | Notes |
|--------|-----------|-------|
| `AssignEffect` | `Assignment(target, value)` | Unique properties wrap `EnsureUnique` then assign |
| `CompositeEffect` | `Block(nodes)` | Sub-effects lowered recursively. A sub-effect that cannot lower throws (no silent drop) |
| `ConditionalEffect` | `IfStatement(cond, thenBlock, elseBlock?)` | Mixed if+create is one tree |
| `StageTransitionEffect` | Assignment of `CurrentStage` + `Invoke(Member(This, "Notify"), stageName)` | Same tree on runtime and emit |
| `InvokeActionEffect` | Self: `Invoke(Member(This, action), args)`. Cross-entity: `this.Rel.Action(args)` with a linked-target `DomainResult.Failure` guard | Same tree on runtime and emit |
| `ForEachInvokeEffect` | Fail-fast `ForEachLoop` over a **OneToMany** collection nav | Zero records is a no-op (no `Failure`) |
| `CreateEntityInstance` | `this.Create(typeName, prop, value, …)` | Notify-shaped Store job; C# factory may call `Stay.Create` as host bind |
| `CreateEntityInRelationship` | `this.CreateIn(relName, prop, value, …)` | Store.CreateIn registers and links; C# factory may call `CreateNav` as host bind |

```csharp
RuntimeAnalysisCache.GetOrLower(domain, session, analysis);
var tree = RuntimeAnalysisCache.TryGetOperation(domain, key, out var cached)
    ? cached
    : effectPass.LowerActionBody(effects); // subscriptions / transition batches
var compiled = Interpreter.CompileChecked(tree, typeProvider);
using var exec = Interpreter.Execute(compiled, s => s.SetArgs(new object?[] { this }));
if (exec.Result.Value is DomainResult { IsSuccess: false } failed)
    return failed;
```

### 2b. Direct-Execution Path (deleted)

No Effect-IR walk at simulate. `CreateChildInstance` exists only as the body of `Store.Create` / instance `Create` when no Store is bound.

> **Removed 2026-08-10:** `DeleteEntityInstance`, `LinkRelationshipEffect`, `UnlinkRelationshipEffect`,
> and `TransitionRelationshipEffect`. Linking existing instances is the interpreter host's `Link` /
> `Unlink` (MCP `link_instances` / `unlink_instances`).
>
> **Removed 2026-09-03:** `ExecuteStructured`, `RequiresDirectExecution`, `HasEffectDependentConditionalCreate`,
> `CreateByType` / `CreateInNav` / `ProbeCreateByType` as shipped factories.

### 2c. Dispatch Decision Tree

```
ExecuteEffectList(effects)
  │
  ├─ named action / OnEntry: GetOrLower → TryGetOperation (runtime-shaped tree)
  ├─ subscription / transition batch: LowerActionBody
  │
  └─ Interpreter.CompileChecked → Execute
      ├─ AssignEffect  → Assignment (+ EnsureUnique)
      ├─ CompositeEffect → Block
      ├─ ConditionalEffect → IfStatement
      ├─ StageTransitionEffect → CurrentStage Assignment + Invoke Notify
      ├─ InvokeActionEffect → Invoke(Member(...))
      ├─ ForEachInvokeEffect → ForEachLoop
      ├─ CreateEntityInstance → this.Create(name, prop, value, …)
      └─ CreateEntityInRelationship → this.CreateIn(rel, prop, value, …)
```

### 2d. No placeholder node is shipped meaning

A composite/conditional sub-effect that cannot lower throws `InvalidOperationException`. All shipped effects lower on both runtime and emit paths. The `Comment` node that once served as such a marker was deleted (#391); no AST node is a lowering-gap marker. The lowering cursor (`SourceStageName`) advances after each hop's own exit and before its target's entry, so each hop exits its own source and a nested chain ends on its innermost target. It is null — a per-stage exit switch — at exactly these points: inside a `for` body and after a loop whose body holds a hop or a self-`invoke`; after a conditional (`if`/`else`) whose then or else branch holds a hop or a self-`invoke` (the else branch itself starts from the stage the conditional was entered in, not the stage a then-hop advanced to); and after every self-`invoke` (a callee may transition, and lowering carries no transitive fact for that). A guarded hop's advance holds only inside its own branch. An exit-block hop whose target can differ from the target of a hop that leaves the same stage is an Analyze error (DMEFF017), so the cursor is never asked to resolve a differing exit target on a reachable path; an exit block also rejects `invoke`, `create`, `create in` and `for … invoke` (DMEFF018). The per-stage exit switch is a chain of else-ifs over `CurrentStage`, so at most one stage's exit runs per hop. An exit-block hop whose target equals the leaving hop's target lowers to nothing: the leaving hop owns the `CurrentStage` assignment, the target's entry effects and the notify, once each, and the effects after an exit-block hop run before the landing. One limit remains: a cross-entity or fan-out `invoke` that reaches back into the caller's instance can leave the cursor stale (residual accepted on #683). Clocks (`now`/`today`/`guid`) lower to static BCL members the VM executes — they are not rewritten to host literals.

---

## 3. Policy Evaluation

Policies are boolean guard expressions attached to entities, stages, or actions. Evaluation is **lower → compile → execute**. Quantifiers stay in the tree as `ForEachLoop`s; `Rel exists` and path-prefix stay in the tree as Notify-shaped Store jobs.

### 3a. Full Path

```
Policy.Expression (DomainExpression)
  │
  ├─ DomainExpressionLoweringPass.Lower(expr, entityParam)
  │   Rel exists → ExistsRelated; any/all/none/count → ForEachLoop over
  │   the collection nav (§4); to-one path-prefix → GetRelatedOne + TypeCast
  │   to the target entity.
  │   Action-parameter roots stay bag Member reads.
  │
  ├─ Interpreter.CompileChecked(lowered, typeDefAnalyzer)
  │
  ├─ Interpreter.Execute(compiled, args: this)
  │
  └─ coerce bool / long / null
```

```csharp
public bool EvaluatePolicy(Policy policy) {
    var pass = new DomainExpressionLoweringPass(new LoweringContext(
        entityParam, Analysis: analysis, Domain: Domain,
        IsRelationshipNavigation: …, SourceEntityName: Entity.Name));
    var lowered = pass.Lower(policy.Expression, entityParam);
    var compiled = Interpreter.CompileChecked(lowered, _typeDefAnalyzer);
    using var exec = Interpreter.Execute(compiled, s => s.SetArgs(new object?[] { this }));
    …
}
```

### 3b. Action Guard Pipeline

When `InvokeAction` is called, policies are evaluated in order:

```
InvokeAction(actionName, args)
  │
  ├─ Inject args into _values (action parameter bag)
  ├─ Evaluate action-level policies    → if any fail → Blocked
  ├─ Evaluate current-stage policies   → if any fail → Blocked
  ├─ Evaluate entity-level policies    → if any fail → Blocked
  ├─ Execute effects (see §2)
  └─ Clean up args from _values
```

---

## 4. Quantifiers and store reads in the tree

Q3′ quantifiers (`any`, `all`, `none`, `count … where`) lower to plain loop nodes, the same tree on simulate and print (`DomainExpressionLoweringPass.LowerFilteredQuantifier`):

```
result = init;                       // any: false, all/none: true, count: 0
foreach (var itemN in this.Rel) {    // all also sets sawItem = true
    <body statements>
    if (<match>) { result = …; break; }   // count: result = result + 1, no break
}
// value: result (all: sawItem && result, so an empty collection is false)
```

The quantifier's statements sit immediately before the statement that reads its value (`LoweredExpression.Before`). Nested quantifiers put their loops inside the outer loop body, and all locals in one method come from one `LocalNames`. The VM runs `ForEachLoop` / `BreakStatement` directly (`DirectVmAbiEmitter`). The C# export prints the same loop. Bare `count Rel` is `this.Rel.Count`.

On the simulate path the collection is the dictionary read of the nav on `This`: the outbound linked targets from the Store (`ReadLinkedTargets`, an empty list when unlinked). Without a Store it throws. The export reads the entity's own collection property.

Execute-time `PreprocessQuantifiers` → literals is gone. A rewrite to literals is wrong when the same action creates then queries.

### 4a. Store reads

On the simulate path, `Rel exists` and to-one path-prefix lower to Notify-shaped methods on `This`. Dictionary `This` cannot Member-read `Store`, so the VM invokes those methods, and their bodies walk outbound links.

| Domain | Runtime tree | C# export | Notes |
|--------|--------------|-----------|-------|
| `Rel exists` | `ExistsRelated(relName)` | to-one: `this.Rel != null`; collection: `this.Rel.Count != 0` | False when no links; unknown rel throws |
| to-one path-prefix | `ExistsRelated(rel) ? ((Target)GetRelatedOne(rel)).Leaf : false` | `this.Rel!.Leaf` | Simulate: false when unlinked, many links fail closed. Export: an unlinked hop throws `NullReferenceException` (known gap); `require` gates return `DomainResult.Failure` first |
| action-parameter root (`sku ListPrice`) | `Member(param, leaf)` | same | Not a store hop |

## 5. Cross-Entity and For-Invoke Flow

`InvokeActionEffect` and `ForEachInvokeEffect` lower to Syntax AST on both runtime and emit. There is no `ExecuteInvokeEffect`. Runtime `This` has no CLR method for domain actions, so `InvokeNamed` runs the action (Notify still hits the real CLR method first).

| Case | Lowered to | Behavior |
|------|------------|----------|
| Self-invoke | `Invoke(Member(This, action), args)` | Analysis sees the action on the type def; C# prints `this.Checkout()`. Nested Failure is discarded like C# `this.Foo();` |
| Singular cross-entity | `this.Rel.Action(args)` with a linked-target `DomainResult.Failure` guard before deref | Same tree on runtime and emit. Does not wrap `IsSuccess` |
| For-invoke | Fail-fast `ForEachLoop` over a **OneToMany** collection nav | Analysis rejects ManyToMany / OneToOne. VM walks `IList` (fail-loud non-IList). Per-item `if (!result.IsSuccess) return result`. Zero records is a no-op; `ExecuteEffect` throws on a failed program result |

---

## 6. Lowering Pass Architecture

### 6a. Dispatch Bases

Two abstract dispatch bases own **one switch statement each** for their respective type hierarchy.

| Base Class | Hierarchy | Default behavior |
|-----------|-----------|------------------|
| `EffectDispatch<TResult>` | 11 Effect subtypes | `Default()` returns per-concern fallback |
| `DomainExpressionDispatch<TResult>` | 20 expression subtypes | `Default()` returns per-concern fallback |

Each base has:
- A `Route(Effect/DomainExpression)` method with an exhaustive switch — **adding a subtype causes a compile error here**
- Virtual methods named by the subtype (`StageTransition`, `PropertyAccess`, etc.) — no `Visit*` pattern names
- The default catch-all throws `NotSupportedException` for unknown types

```csharp
public abstract class EffectDispatch<TResult> {
    protected abstract TResult Default();

    protected virtual TResult StageTransition(StageTransitionEffect e) => Default();
    protected virtual TResult Assign(AssignEffect e) => Default();
    // ... one per subtype

    public TResult Route(Effect effect) => effect switch {
        StageTransitionEffect e => StageTransition(e),
        AssignEffect e          => Assign(e),
        // ... every arm explicit
        _ => throw new NotSupportedException($"...")
    };
}
```

### 6b. Concrete Subclasses

| Concern | Subclass | Result Type | Pattern |
|---------|----------|-------------|---------|
| Expression → Syntax AST | `DomainExpressionLoweringPass` | `LoweredExpression` | Inherits `DomainExpressionDispatch<LoweredExpression>` |
| Effect → Syntax AST | `EffectLoweringPass` | `Node?` | Inherits `EffectDispatch<Node?>`; shipped effects lower to a real node |
| Effect → DSL text | `EffectPrinter` (nested in `DomainDslPrinter`) | `object?` | Inherits `EffectDispatch<object?>` |
| Expression → DSL text | `ExpressionPrinter` (nested in `DomainDslPrinter`) | `string` | Inherits `DomainExpressionDispatch<string>` |

### 6c. LoweringContext

Both lowering passes accept `LoweringContext` (`src/Poly.DomainModeling/Lowering/LoweringContext.cs`). It is a record whose first members are the current-instance `Subject` and optional `Parameters`, followed by optional lowering state: analysis metadata, domain, `UseThisReference` (export vs runtime shape), stage and enum names, navigation resolvers, the action result type, and `Names`, the shared `LocalNames` generator that keeps every local in one method unique.

```csharp
public sealed record LoweringContext(
    Node Subject,
    IReadOnlyDictionary<string, Node>? Parameters = null,
    // … optional members; see LoweringContext.cs
    LocalNames? Names = null
);
```

This ensures both passes see the same context and eliminates the mismatch where `EffectLoweringPass` previously created its own `DomainExpressionLoweringPass` without sharing parameters.

---

## 7. Relationship Navigation Lowering

`RelationshipNavigation("customer", PropertyAccess("Tier"))` lowers to a Member chain:

```csharp
// DomainModeling:
RelationshipNavigation("customer", PropertyAccess("Tier"))

// Lowered Syntax AST:
Member(Member(entityParam, "customer"), "Tier")
```

The outer `Member(entityParam, "customer")` resolves the relationship name. At the Syntax AST level, this is an unresolved Member — it has no analysis metadata because "customer" is a relationship name, not a CLR property. The VM's `EmitResolvedMember` fallback for unresolved members returns the entire instance as a passthrough (the instance is the `IDictionary`). The inner `Member("Tier")` then resolves via the standard `ITypeDefinitionProvider` path (dictionary indexer on the target entity's type definition).

**This works but is semantically misleading.** The outer Member should conceptually read "navigate the relationship," not "access a property." Future work may introduce a dedicated navigation IR node that makes this distinction explicit.

---

## 8. Subscription Fan-Out

A stage transition runs the module's `Notify{Stage}Subscribers` body. That body walks the subscriber registry the interpreter host maintains when it links or unlinks. This is **not** a separate effect interpreter — the notify body is the same tree print emits.

```
Instance transitions to stage
  → module Notify{Stage}Subscribers
    → walk the subscriber registry on the watched target
    → for each subscriber, run the cached When… handler
      (quantifier loop is the lowered ForEach / early-exit the module already contains)
```

The registry is host bookkeeping beside the bag. The effects are the module.

---

## 9. Known Limitations & Future Work

| Area | Current | Desired |
|------|---------|---------|
| **Quantifier lowering** | `ForEachLoop` + `BreakStatement` over the collection nav; simulate and print run the same loop | — |
| **Relationship navigation** | Runtime: `ExistsRelated` guard + `GetRelatedOne` + TypeCast (unlinked → false). C#: `this.Rel!.Leaf` (unlinked → `NullReferenceException`) | Same answer on both paths |
| **Effect lowering** | One operation tree (`this.Create` / `CreateIn` / `EnsureUnique`). Named invoke looks up `session.Lower` cache. Sequential transitions update `SourceStageName`. | Bind an EF Store so C# factories do not wrap `Stay.Create` / `CreateNav` |
| **ParameterAccess in DSL** | Product spelling is a **bare identifier** (`PropertyAccess`) | L3 — no separate parameter authoring syntax |
| **Clock keywords** | Clocks lower to BCL members (`DateTime.UtcNow`, `DateOnly.FromDateTime`, `Guid.CreateVersion7`); VM executes them | Injectable `TimeProvider` (not a product seam) |

## 10. Related Documents

| Document | Purpose |
|----------|---------|
| [`src/Poly.Interpretation/README.md`](../../src/Poly.Interpretation/README.md) | Interpretation system overview (below this layer) |
| [`vm-abi-reference.md`](vm-abi-reference.md) | VM ABI, frame layout, register model (below this layer) |
| [`docs/CORE.md`](../CORE.md) | Module boundaries and pipeline ownership |
| `src/Poly.DomainModeling/Runtime/ModuleInstanceExecutor.cs` | Interpreter host; named invoke runs the cached module on the dictionary |
| `src/Poly.DomainModeling/Lowering/DomainExpressionLoweringPass.cs` and its `DomainExpressionLoweringPass.*.cs` partials | Expression → Syntax AST lowering |
| `src/Poly.DomainModeling/Lowering/EffectLoweringPass.cs` | Effect → Syntax AST lowering |
| `src/Poly.DomainModeling/EffectDispatch.cs` | Effect dispatch base class |
| `src/Poly.DomainModeling/DomainExpressionDispatch.cs` | Expression dispatch base class |
| `src/Poly.DomainModeling/Lowering/LoweringContext.cs` | Shared lowering context |