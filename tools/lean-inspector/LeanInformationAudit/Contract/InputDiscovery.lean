import LeanInformationAudit.Contract.SourceAudit

open Lean

/-- Detach the compiler input fact before releasing mapped olean regions. -/
@[noinline] private unsafe def emitInputProjection (moduleName : String)
    (parts : Array (ModuleData × CompactedRegion)) (destination : String) : IO Nat := do
  let mut constants : Std.HashMap Name ConstantInfo := {}
  for (data, _) in parts do
    for info in data.constants do constants := constants.insert info.name info
  let mut inputs := #[]
  for (name, info) in constants.toArray.qsort (fun a b => a.1.toString < b.1.toString) do
    let head := info.type.getAppFn.constName?.getD .anonymous
    unless LeanInformationAudit.Contract.SourceAudit.isInput info do continue
    discard <| IO.ofExcept (LeanInformationAudit.Contract.SourceAudit.checkInputDefinition info)
    if head == `LeanInformationAudit.Contract.ExpectedDeclaration then
      throw <| IO.userError s!"contract.root_structure:independent_expected_not_allowed:{moduleName}:{name}"
    inputs := inputs.push (Json.mkObj [("type", toJson head.toString),
      ("owner", toJson moduleName), ("name", toJson name.toString)])
  let temporary := destination ++ ".tmp"
  try
    IO.FS.writeFile temporary ((Json.mkObj [
      ("schema", toJson "stratalint-judge-input-projection-v1"),
      ("module", toJson moduleName), ("inputs", Json.arr inputs)]).compress ++ "\n")

    IO.FS.rename temporary destination
  finally
    if ← (System.FilePath.mk temporary).pathExists then IO.FS.removeFile temporary
  return inputs.size

@[noinline] private unsafe def project (paths : Array String) (moduleName destination : String) :
    IO (Array CompactedRegion × Except IO.Error Nat) := do
  let mut parts : Array (ModuleData × CompactedRegion) := #[]
  let result ← try
    for path in paths do
      let part ← CompactedRegion.read (α := ModuleData) (System.FilePath.mk path) (parts.map (·.2))
      parts := parts.push part
    pure (.ok (← emitInputProjection moduleName parts destination))
    catch error => pure (.error error)
  return (parts.map (·.2), result)

unsafe def main (args : List String) : IO UInt32 := do
  try
    let rows ← match args with
      | ["--batch", path] => do
        let json ← IO.ofExcept <| Json.parse (← IO.FS.readFile path)
        let rows ← IO.ofExcept json.getArr?
        rows.mapM fun row => do
          let values ← IO.ofExcept row.getArr?
          unless values.size == 3 do throw <| IO.userError "expected three strings"
          values.toList.mapM (fun value => IO.ofExcept value.getStr?)
      | _ => pure #[args]
    for row in rows do
      let [moduleName, olean, destination] := row
        | throw <| IO.userError "expected module, own olean and destination"
      let mut paths := #[]
      for suffix in #["", ".server", ".private"] do
        let path := olean ++ suffix
        if ← (System.FilePath.mk path).pathExists then paths := paths.push path
      unless paths[0]? == some olean do
        throw <| IO.userError s!"contract.discovery:missing_olean:{moduleName}"
      let (regions, result) ← project paths moduleName destination
      for region in regions.reverse do region.free
      let count ← IO.ofExcept result
      IO.println s!"LEAN_INSPECTOR_DISCOVER module={moduleName} inputs={count}"
      if let some path ← IO.getEnv "STRATALINT_INSPECTOR_MODULE_WORK" then
        IO.FS.withFile path .append fun out => out.putStr <| (Json.mkObj [
        ("operation", toJson "discover"), ("module", toJson moduleName)]).compress ++ "\n"
    return 0
  catch error =>
    (← IO.getStderr).putStrLn s!"input-discovery: {error}"
    return 1
