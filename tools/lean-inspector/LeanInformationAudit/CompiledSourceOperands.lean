import LeanInformationAudit.CompiledSourceScope

namespace LeanInformationAudit.CompiledSourceOperands
open Lean RegistrationGates
abbrev Context := CompiledSourceScope.Context

private def fail [Monad m] [MonadLiftT IO m] (reason : String) : m α :=
  liftM (m := IO) (throw (IO.userError reason) : IO α)

private def getConstInfo (name : Name) : ReaderT Context IO ConstantInfo := do
  let some info := (← read).provenance.view.find? name
    | fail s!"incomplete_closure:E7.compiled_constant:{name}"
  return info

private def unsafeOrExternal (context : Context) (info : ConstantInfo) : Bool :=
  info.isUnsafe || context.implementedBy info.name || context.extern info.name

private def literalHead (context : Context) (name : Name) : Bool := Id.run do
  let view := context.provenance.view
  let some info := view.find? name | return false
  -- Array.push carries the pinned compiler's extern marker.
  unless info.name == name && view.ownerOf name == some `Init.Prelude && !info.isUnsafe &&
      !context.implementedBy name && context.extern name == (name == ``Array.push) do return false
  return match name with
    | ``Lean.Syntax | ``Lean.Syntax.Preresolved | ``Lean.Name | ``Nat | ``String => info.isInductive
    | ``Lean.Syntax.node | ``Lean.Syntax.ident | ``Lean.SourceInfo.none |
      ``Lean.Name.anonymous | ``Lean.Name.str | ``Lean.Name.num |
      ``Lean.Syntax.Preresolved.namespace | ``Lean.Syntax.Preresolved.decl |
      ``List.nil | ``List.cons => info.isCtor
    | ``Lean.mkAtom | ``String.toRawSubstring | ``Array.empty | ``Array.push |
      ``Lean.Name.mkStr1 | ``Lean.Name.mkStr2 | ``Lean.Name.mkStr3 | ``Lean.Name.mkStr4 |
      ``Lean.Name.mkStr5 | ``Lean.Name.mkStr6 | ``Lean.Name.mkStr7 | ``Lean.Name.mkStr8 |
      ``OfNat.ofNat | ``instOfNatNat =>
      match info with
      | .defnInfo definition => definition.safety == .safe
      | _ => false
    | _ => false

private inductive QuotationPart where
  | syntax | children | substring
  | name (stringParts : Nat := 0) (hasNumericPart : Bool := false)
  | preresolved
  | list (element : Name) | string | nat | natIndex (n : Nat) | natInstance (n : Nat)
  | constant (name : Name)

private abbrev QuotationM := OptionT Contract.CompiledExpressions.M

private def quotationApp (context : Context) (e : Expr) (depth : Nat) :
    QuotationM (Name × List Expr) := do
  let mut fn := e
  let mut args := []
  -- Name.mkStr8 has the longest application spine in the quotation grammar.
  for _ in [:9] do
    liftM (Contract.CompiledExpressions.step depth)
    match fn with
    | .app f a =>
      fn := f
      args := a :: args
    | .const name levels =>
      let expected := if name == ``Array.empty || name == ``Array.push ||
          name == ``List.nil || name == ``List.cons || name == ``OfNat.ofNat then [.zero] else []
      guard (levels == expected && literalHead context name)
      return (name, args)
    | _ => failure
  failure

/-- One production in the kernel expression grammar of Lean 4.35's
quoteAutoTactic and the ToExpr instances it uses. -/
private def quotationChildren (context : Context) (part : QuotationPart) (e : Expr)
    (depth : Nat) : QuotationM (List (QuotationPart × Expr)) := do
  match part with
  | .string =>
    liftM (Contract.CompiledExpressions.step depth)
    let .lit (.strVal _) := e | failure
    return []
  | .natIndex n =>
    liftM (Contract.CompiledExpressions.step depth)
    let .lit (.natVal index) := e | failure
    guard (index == n)
    return []
  | _ => pure ()
  let (head, args) ← quotationApp context e depth
  match part, head, args with
    | .syntax, ``Lean.mkAtom, [value] => pure [(.string, value)]
    | .syntax, ``Lean.Syntax.node, [info, kind, children] =>
      pure [(.constant ``Lean.SourceInfo.none, info), (.name, kind), (.children, children)]
    | .syntax, ``Lean.Syntax.ident, [info, spelling, name, resolved] =>
      pure [(.constant ``Lean.SourceInfo.none, info), (.substring, spelling),
        (.name, name), (.list ``Lean.Syntax.Preresolved, resolved)]
    | .children, ``Array.empty, [type] => pure [(.constant ``Lean.Syntax, type)]
    | .children, ``Array.push, [type, previous, child] =>
      pure [(.constant ``Lean.Syntax, type), (.syntax, child), (.children, previous)]
    | .substring, ``String.toRawSubstring, [value] => pure [(.string, value)]
    -- ToExpr uses mkStr1 through mkStr8 for short names made only of strings.
    | .name count numeric, ``Lean.Name.anonymous, [] =>
      guard (count == 0 || count > 8 || numeric) *> pure []
    | .name count numeric, ``Lean.Name.str, [parent, value] =>
      pure [(.string, value), (.name (count + 1) numeric, parent)]
    | .name count _, ``Lean.Name.num, [parent, value] =>
      pure [(.nat, value), (.name count true, parent)]
    | .name 0 false, _, _ =>
      let heads := #[``Lean.Name.mkStr1, ``Lean.Name.mkStr2, ``Lean.Name.mkStr3, ``Lean.Name.mkStr4,
        ``Lean.Name.mkStr5, ``Lean.Name.mkStr6, ``Lean.Name.mkStr7, ``Lean.Name.mkStr8]
      guard (args.length > 0 && heads[args.length - 1]? == some head)
      pure (args.map fun arg => (.string, arg))
    | .preresolved, ``Lean.Syntax.Preresolved.namespace, [name] => pure [(.name, name)]
    | .preresolved, ``Lean.Syntax.Preresolved.decl, [name, fields] =>
      pure [(.name, name), (.list ``String, fields)]
    | .list element, ``List.nil, [type] => pure [(.constant element, type)]
    | .list element, ``List.cons, [type, value, tail] =>
      let item := if element == ``String then QuotationPart.string else .preresolved
      pure [(.constant element, type), (item, value), (.list element, tail)]
    | .nat, ``OfNat.ofNat, [type, index, instanceArg] =>
      liftM (Contract.CompiledExpressions.step (depth + 1))
      let .lit (.natVal n) := index | failure
      pure [(.constant ``Nat, type), (.natInstance n, instanceArg)]
    | .natInstance n, ``instOfNatNat, [index] => pure [(.natIndex n, index)]
    | .constant name, _, [] => guard (name == head) *> pure []
    | _, _, _ => failure

private def checkQuotation (context : Context) (body : Expr) : QuotationM Unit := do
  let mut pending := [(QuotationPart.syntax, body, 0)]
  while let (part, e, depth) :: rest := pending do
    let children ← quotationChildren context part e depth
    pending := children.foldr (init := rest) fun (child, arg) rest =>
      -- Each node in a list or array spine costs work at the same nesting depth.
      let childDepth := match part, child with
        | .children, .children | .list _, .list _ => depth
        | _, _ => depth + 1
      (child, arg, childDepth) :: rest

private def quotationBody? (context : Context) (tactic : Name) : Option Expr := do
  let view := context.provenance.view
  guard (view.ownerOf ``autoParam == some `Init.Tactics)
  let .defnInfo wrapper ← view.find? ``autoParam | none
  let .abbrev := wrapper.hints | none
  let [u] := wrapper.levelParams | none
  let sort := mkSort (.param u)
  let syntaxType := mkConst ``Lean.Syntax
  guard (wrapper.safety == .safe && !unsafeOrExternal context (.defnInfo wrapper) &&
    wrapper.type == .forallE `α sort (.forallE `tactic syntaxType sort .default) .default &&
    wrapper.value == .lam `α sort (.lam `tactic syntaxType (.bvar 1) .default) .default)
  let .defnInfo quotation ← view.find? tactic | none
  guard (quotation.name == tactic && (view.ownerOf tactic).isSome && quotation.safety == .safe &&
    !unsafeOrExternal context (.defnInfo quotation) &&
    quotation.levelParams.isEmpty && quotation.type == syntaxType && literalHead context ``Lean.Syntax)
  let .opaque := quotation.hints | none
  return quotation.value

private abbrev QuotationCache := IO.Ref (NameMap Bool)

private def annotatedType? [Monad m] (context : Context) (cache : QuotationCache)
    (scan : Contract.CompiledExpressions.M Bool → m Bool) (e : Expr) (isType : Bool) : m (Option Expr) := do
  unless isType do return none
  let .app (.app (.const ``autoParam [_]) type) (.const tactic []) := e | return none
  let canonical ← scan do
    Contract.CompiledExpressions.step 0
    if let some canonical := (← cache.get).find? tactic then return canonical
    let canonical ← match quotationBody? context tactic with
      | none => pure false
      | some body => Option.isSome <$> (checkQuotation context body).run
    cache.modify fun entries => entries.insert tactic canonical
    return canonical
  return if canonical then some type else none

private structure State where
  identity : WalkState
  visited : Std.HashSet (Expr × Bool) := {}
  declarations : Std.HashSet (Name × List Level) := {}
  source : NameSet := {}
  quotations : QuotationCache
  remaining : Nat

private abbrev M := StateT State (ReaderT Context IO)
private def debit : M Unit := do
  let context := (← read).provenance
  if context.heartbeatLimit != 0 &&
      (← IO.getNumHeartbeats) - context.heartbeatStart > context.heartbeatLimit then
    fail "incomplete_closure:E8.source_operand_heartbeats"
  unless (← get).remaining > 0 do fail "incomplete_closure:E8.source_operands"
  modify fun s => { s with remaining := s.remaining - 1 }

private def typeQuery (action : Contract.CompiledExpressions.M α)
    (operation : String := "type_shape") : M α := do
  let (value, work) ← try
    (RegistrationGates.compiledQueryWork action (← get).remaining).run (← read).provenance
  catch error => fail s!"{error}; source_query={operation}; remaining={(← get).remaining}"
  modify fun state => { state with remaining := state.remaining - work }
  return value

private def withLocal (name : Name) (bi : BinderInfo) (type : Expr)
    (value : Option Expr) (body : Expr → M α) : M α := do
  let locals := (← read).provenance.locals
  let mut index := (← get).identity.nextLocal
  while locals.contains ⟨Name.num `compiledOperandLocal index⟩ do index := index + 1
  modify fun s => { s with identity := { s.identity with nextLocal := index + 1 } }
  let id : FVarId := ⟨Name.num `compiledOperandLocal index⟩
  let locals := match value with
    | none => locals.mkLocalDecl id name type bi
    | some value => locals.mkLetDecl id name type value
  withReader (fun context : Context => { context with provenance :=
    { context.provenance with locals } }) (body (mkFVar id))

private def sourceConstants (context : Context) (cache : QuotationCache) (e : Expr) (isType : Bool) :
    Contract.CompiledExpressions.M (List Name) := do
  let mut pending := [(e, isType, 0)]
  let mut visited : Std.HashSet (Expr × Bool) := {}
  let mut found : NameSet := {}
  let mut names := #[]
  while let (e, isType, depth) :: rest := pending do
    pending := rest
    Contract.CompiledExpressions.step depth
    if visited.contains (e, isType) then continue
    visited := visited.insert (e, isType)
    let child := fun e isType => (e, isType, depth + 1)
    if let some type ← annotatedType? context cache id e isType then
      pending := child type true :: pending
      continue
    match e with
    | .app (.const ``lcProof []) type =>
      pending := child (mkConst ``lcProof) false :: child type true :: pending
    | .app f a => pending := child f false :: child a false :: pending
    | .forallE _ domain body _ => pending := child domain true :: child body true :: pending
    | .lam _ domain body _ => pending := child domain true :: child body false :: pending
    | .letE _ type value body _ =>
      pending := child type true :: child value false :: child body isType :: pending
    | .mdata _ body => pending := child body isType :: pending
    | .const name _ | .proj name _ _ =>
      unless found.contains name do
        found := found.insert name
        names := names.push name
      if let .proj _ _ body := e then pending := child body false :: pending
    | _ => pure ()
  return names.toList

/-- Source operands are compiler declarations reached from the raw statement and
their types. Only repository data bodies are unfolded for this inventory. -/
private def sourceNames (cache : QuotationCache) (expression : Expr) (isType : Bool) (fuel : Nat) :
    ReaderT Context IO (NameSet × Nat) := do
  let context ← read
  let view := context.provenance.view
  let action : Contract.CompiledExpressions.M NameSet := do
    let mut pending ← sourceConstants context cache expression isType
    let mut found : NameSet := {}
    while let n :: rest := pending do
      pending := rest
      if found.contains n then continue
      Contract.CompiledExpressions.step 0
      found := found.insert n
      let some info := view.find? n
        | fail s!"incomplete_closure:E7.compiled_constant:{n}"
      let some owner := view.ownerOf n
        | fail s!"incomplete_closure:E7.compiled_owner:{n}"
      let type ← try Contract.CompiledExpressions.erase info.type
        catch error => fail s!"{error}; source_declaration_type={n}"
      pending := (← sourceConstants context cache type true) ++ pending
      if (`D5).isPrefixOf owner then
        if !(← Contract.CompiledExpressions.propositionShape info.type) then
          if let some value := info.value? then
            let value ← try Contract.CompiledExpressions.erase value
              catch error => fail s!"{error}; source_declaration_value={n}"
            pending := (← sourceConstants context cache value false) ++ pending
    return found
  let (found, work) ← (RegistrationGates.compiledQueryWork action fuel).run (← read).provenance
  return (found, fuel - work)

private partial def visit (e : Expr) (depth : Nat := 0)
    (varyingLaw : Option Expr := none) (lawBody : Option Expr := none)
    (isType : Bool := false) : M Unit := do
  try visitCore e depth varyingLaw lawBody isType
  catch error =>
    if error.toString.contains "source_operand=" then throw error
    fail s!"{error}; source_operand={e.getAppFn.constName?.getD .anonymous}"

where visitCore (e : Expr) (depth : Nat) (varyingLaw lawBody : Option Expr) (isType : Bool) : M Unit := do
  debit
  if depth > 256 then fail "incomplete_closure:E8.source_operand_depth"
  -- An annotation visited as a type can still require ordinary traversal as data.
  let key := (e, isType && (e.isMData || e.isLet || e.isAutoParam))
  if (← get).visited.contains key then return
  modify fun s => { s with visited := s.visited.insert key }
  if let some type ← annotatedType? (← read) (← get).quotations
      (typeQuery · "auto_param_quotation") e isType then
    visit type (depth + 1) varyingLaw lawBody true
    return
  let state ← get
  let env := (← read).provenance.view
  -- This branch already settles rigid proposition identity by compiled shape comparison
  -- below. Do not first expand the same complete telescope through the legacy
  -- statement-apart grammar. Raw heads, types and dependencies are still checked.
  let (_, identity) ← ((RegistrationGates.Compiled.argumentIdentityNode env e
    (deferStatementApart := true)).run state.identity).run (← read).provenance
  if identity.forbidden then fail "forbidden_dependency:source.operand_identity"
  if identity.incomplete then
    (← read).provenance.trace s!"source operand incomplete remaining={(← get).remaining}; \
      identity_remaining={identity.exprFuel}; expression={repr e}"
    fail "incomplete_closure:source.operand_identity"
  let identity ← if identity.unclassified.isSome then do
      -- The finite grammar can leave an opaque source proposition undecided.
      -- Compiled shape comparison settles only statement identity; it grants no
      -- readout/source correspondence (checked independently by SourceScope).
      let type ← typeQuery (Contract.CompiledExpressions.typeShape e)
      let candidate ← if type == mkSort .zero then pure e
        else if ← typeQuery (Contract.CompiledExpressions.propositionShape type) "proposition" then pure type
        else fail s!"incomplete_closure:source.operand_identity:{repr e}; type={repr type}"
      if candidate.hasMVar || candidate.hasLevelMVar then
        fail "incomplete_closure:source.identity_metavariable"
      let same ← try
        -- Registration.variation proves this complete Law takes both truth
        -- values as its arbitrary realization varies. Its exact generic body
        -- cannot be a fixed closed source proposition. Proper subexpressions
        -- retain the ordinary identity checks and every raw dependency is visited.
        if candidate.hasFVar && lawBody.any (candidate.equal ·) then pure false
        else if ← typeQuery (Contract.CompiledExpressions.apartTypes candidate identity.statement)
            "rigid_type_heads" then pure false
        else typeQuery (Contract.CompiledExpressions.sameShape candidate identity.statement) "statement_identity"
      catch error =>
        (← read).provenance.trace s!"statement identity failed candidate={repr candidate}; statement={repr identity.statement}"
        throw error
      if same then fail "forbidden_dependency:source.operand_identity"
      pure { identity with unclassified := none }
    else pure identity
  modify fun s => { s with identity }
  -- Proof propositions remain raw dependencies, proof bodies are opaque.
  if ← typeQuery (do Contract.CompiledExpressions.propositionShape (← Contract.CompiledExpressions.typeShape e)) "proof_classification" then
    visit (← typeQuery (Contract.CompiledExpressions.typeShape e)) (depth + 1) varyingLaw lawBody true
    return
  let child := fun e (isType : Bool) => visit e (depth + 1) varyingLaw lawBody isType
  match e with
  | .app f a => child f false; child a false
  | .lam n t b bi =>
    child t true
    withLocal n bi t none fun x => do
      let body := b.instantiate1 x
      let lawBody := if varyingLaw.any (e.consumeMData.equal ·) then some body else lawBody
      visit body (depth + 1) varyingLaw lawBody
  | .forallE n t b bi =>
    child t true
    withLocal n bi t none fun x => child (b.instantiate1 x) true
  | .letE n t v b _ =>
    child t true
    child v false
    withLocal n .default t (some v) fun x => child (b.instantiate1 x) isType
  | .mdata _ b => child b isType
  | .proj _ _ b => child b false
  | .const name levels =>
    if (← get).declarations.contains (name, levels) then return
    modify fun s => { s with declarations := s.declarations.insert (name, levels) }
    let info ← getConstInfo name
    if unsafeOrExternal (← read) info then
      fail s!"forbidden_dependency:source.unsafe_or_external:{name}"
    if (← get).source.contains name then return
    if ((← read).provenance.view.getProjectionFnInfo? name).isSome then return
    -- A transparent alias supplies no authority: inspect its raw type and
    -- data body, including recursive declaration references, once per name.
    -- Only the previously resolved source operands are opaque mathematical leaves.
    match info with
    | .inductInfo inductiveInfo =>
      child (info.type.instantiateLevelParams info.levelParams levels) true
      -- A discarded carrier can still carry a whole-statement decision in a field.
      -- Constructor types are data dependencies, even if no constructor is applied.
      for constructor in inductiveInfo.ctors do
        let ctor ← getConstInfo constructor
        child (ctor.type.instantiateLevelParams ctor.levelParams levels) true
    | .ctorInfo _ | .recInfo _ | .quotInfo _ =>
      child (info.type.instantiateLevelParams info.levelParams levels) true
    | .defnInfo definition =>
      child (info.type.instantiateLevelParams info.levelParams levels) true
      child (definition.value.instantiateLevelParams info.levelParams levels) false
    | _ => fail s!"unclassified_form:source.unlinked_operand:{name}"
  | .mvar _ | .bvar _ => fail "unclassified_form:source.open_operand"
  | _ => pure ()

/-- Source linkage supplies the positive operand rule; the existing identity
rejection machinery is applied before any reduction or proof erasure. -/
def check (theoremName : Name) (expressions : Array Expr) (fuel : Nat)
    (law : Option (Expr × Expr) := none) (sourceDefinition : Option Expr := none)
    (checkedFiniteArena : Option Expr := none) : ReaderT Context IO (Array Name × Nat) := do
  let limit := min 524288 fuel
  -- Read the law from the same compiler-checked dependent Registration whose
  -- Variation field certifies nonconstancy. A caller-supplied law must match
  -- that complete field; no proof body or evaluation supplies this authority.
  let (varyingLaw, available) ← match law with
    | none => pure (none, limit)
    | some (record, observed) => do
      let action : CompiledSourceScope.M (Option Expr) := do
        unless record.isConst do fail "unclassified_form:source.variation_record"
        let type ← CompiledSourceScope.projectType record
        let family := `D5.S3.ConceptDynamics.InformationEscape.DependentFamily
        unless type.isAppOfArity (family ++ `Registration) 2 do
          fail "unclassified_form:source.variation_record"
        let expected ← CompiledSourceScope.normalizeHead
          (← CompiledSourceScope.projectField (family ++ `Arena.Law) type.getAppArgs[0]!)
        let observed ← CompiledSourceScope.normalizeHead observed
        unless expected.isLambda && expected.equal observed do
          fail "unclassified_form:source.variation_law"
        return some expected
      action.run limit
  let identity ← (RegistrationGates.Compiled.argumentIdentityState theoremName available).run (← read).provenance
  let theoremType := (← getConstInfo theoremName).type
  let quotations ← IO.mkRef ({} : NameMap Bool)
  let (source, remaining) ← sourceNames quotations theoremType true identity.exprFuel
  let (source, remaining) ← match sourceDefinition with
    | none => pure (source, remaining)
    | some definition => do
      let (definitionSource, remaining) ← sourceNames quotations definition false remaining
      pure (definitionSource.toArray.foldl (init := source) (fun acc name => acc.insert name), remaining)
  -- Only SourceContract supplies this after SourceFinite checks the complete
  -- signature, source observations, all-realization Law and original catalog unit.
  -- Its fixed finite dictionaries are source dependencies; arbitrary registration
  -- helpers do not acquire this authority. Unsafe heads still reject before lookup.
  let (source, remaining) ← match checkedFiniteArena with
    | none => pure (source, remaining)
    | some arena => do
      let (arenaSource, remaining) ← sourceNames quotations arena false remaining
      pure (arenaSource.toArray.foldl (init := source) (fun acc name => acc.insert name), remaining)
  (← read).provenance.trace s!"source operand inventory names={source.size}; \
    remaining={remaining}; initial={limit}; identity_remaining={identity.exprFuel}"
  let action : M Unit := do
    for e in expressions do visit e (varyingLaw := varyingLaw)
    if let some (_, law) := law then visit law (varyingLaw := varyingLaw)
  let (_, state) ← action.run { identity := { identity with exprFuel := remaining }, source, quotations, remaining }
  let used := (remaining - state.remaining) + (remaining - state.identity.exprFuel)
  unless used ≤ remaining do fail "incomplete_closure:E8.source_operand_work"
  (← read).provenance.trace s!"source operands source_names={source.size} \
    raw_visits={remaining - state.remaining} unique_expr={state.visited.size} \
    repeated={remaining - state.remaining - state.visited.size} \
    declarations={state.declarations.size} work={limit - remaining + used}"
  return (state.declarations.toArray.map (·.1), limit - remaining + used)


end LeanInformationAudit.CompiledSourceOperands
