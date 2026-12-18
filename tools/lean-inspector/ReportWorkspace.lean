module

import Lake
import all Lake.Load.Lean.Elab
import Lake.Load.Lean.Eval
import Lake.Load.Package
import Lake.Load.Toml
import Lean.Elab.ParseImportsFast

open System Lean Lake

/- Load the prepared configuration in read-only mode. Calling loadWorkspace here
could materialize packages, and importConfigFile could recompile configuration. -/
private def preparedPackage (cfg : LoadConfig) : LogIO (Package × Array FilePath) := do
  let ⟨cfg, lang⟩ ← resolveConfigFile cfg.pkgName.toString cfg
  let (config, files) ← match cfg.configLang?.get lang with
    | .toml => pure (← loadTomlConfig cfg, #[cfg.configFile])
    | .lean => do
      let file := cfg.configDir / cfg.configFile.fileName.get! |>.withExtension "olean"
      let traceFile := file.addExtension "trace"
      let handle ← IO.FS.Handle.mk traceFile .read
      handle.lock (exclusive := false)
      let trace : ConfigTrace ← IO.ofExcept <| fromJson? (← IO.ofExcept (Json.parse (← handle.readToEnd)))
      unless trace.idx == cfg.pkgIdx && trace.name == cfg.pkgName &&
          trace.configHash == (← computeTextFileHash cfg.configFile) &&
          trace.platform == System.Platform.target && trace.leanHash == cfg.lakeEnv.leanGithash do
        error s!"stale prepared configuration for {cfg.configFile}"
      let env ← importConfigFileCore file cfg.leanOpts
      pure (← LakefileConfig.loadFromEnv env cfg.leanOpts, #[cfg.configFile, file, traceFile])
  return (mkPackage cfg config, files)

private def preparedPackages (dir : FilePath) (lakeEnv : Lake.Env) :
    LogIO (Array Package × Array FilePath × FilePath) := do
  let (root, rootFiles) ← preparedPackage {wsDir := dir, pkgDir := dir, lakeEnv}
  let overrides := root.lakeDir / "package-overrides.json"
  let manifest ← Manifest.load root.manifestFile
  let entries := manifest.packages ++ (← Manifest.tryLoadEntries overrides)
  let byName := entries.foldl (fun map entry => map.insert entry.name entry) (mkNameMap _)
  let packagesDir := dir / manifest.packagesDir?.getD root.relPkgsDir
  let mut pkgs := #[root]
  let mut files := rootFiles.push root.manifestFile
  let mut i := 0
  while i < pkgs.size do
    let parent := pkgs[i]!
    i := i + 1
    for dep in parent.depConfigs.reverse do
      if pkgs.any (·.baseName == dep.name) then continue
      let some entry := byName.find? dep.name | error s!"missing prepared dependency: {dep.name}"
      let storage := packagesDir / entry.dirName
      let pkgDir := match entry.src with
        | .path path false => dir / path
        | .path _ true => storage
        | .git _ _ _ subdir => subdir.elim storage (storage / ·)
      let cfg : LoadConfig := {
        wsDir := dir, pkgDir := ← IO.FS.realPath pkgDir,
        lakeEnv, pkgIdx := pkgs.size, pkgName := entry.name, relConfigFile := entry.configFile,
        lakeOpts := dep.opts, scope := entry.scope}
      let (pkg, configFiles) ← preparedPackage cfg
      pkgs := pkgs.push pkg
      files := files ++ configFiles
  return (pkgs, files, overrides)

/-- Inputs used by Lake's Module.recFetchPreSetup for the default build options. -/
private def compilerConfig (mod : Lake.Module) (env : Lake.Env) (modern : Bool) : Json :=
  let optionHash := mod.leanOptions.values.foldl (init := Hash.nil) fun hash name value =>
    hash.mix (pureHash s!"-D{name}={value.asCliFlagValue}")
  let platform := if mod.platformIndependent == some false then
    some (pureHash System.Platform.target) else none
  Json.arr #[toJson platform, toJson #[pureHash env.leanGithash, optionHash, pureHash modern,
    pureHash mod.name, pureHash mod.pkg.id?, pureHash mod.leanArgs]]

private def nativeConfig (pkgs : Array Package) (env : Lake.Env) (exe : LeanExe)
    (imports : Array Name) : IO Json := do
  let root := exe.root
  let mut mods := #[root]
  let mut dependencies := #[root.pkg]
  let mut i := 0
  while i < dependencies.size do
    let pkg := dependencies[i]!
    i := i + 1
    unless pkg.externLibs.isEmpty do
      throw <| IO.userError s!"unsupported native report dependency: {pkg.baseName}"
    for dep in pkg.depConfigs do
      unless dependencies.any (·.baseName == dep.name) do
        let some dependency := pkgs.find? (·.baseName == dep.name)
          | throw <| IO.userError s!"missing native report dependency: {dep.name}"
        dependencies := dependencies.push dependency
  for name in imports do
    let some mod := pkgs.findSome? (·.findModule? name)
      | throw <| IO.userError s!"no native compiler configuration for {name}"
    mods := mods.push mod
  let exporting := exe.supportInterpreter || !Platform.isWindows
  let mut objects := #[]
  for mod in mods do
    let config := mod.lib.config
    unless config.moreLinkObjs.isEmpty && config.moreLinkLibs.isEmpty && !mod.pkg.bootstrap do
      throw <| IO.userError s!"unsupported native inputs for {mod.name}"
    let facets := mod.nativeFacets exe.supportInterpreter
    let wanted := if exe.supportInterpreter then Module.oExportFacet else Module.oFacet
    unless facets.map (·.name) == #[wanted] && mod.backend != .llvm do
      throw <| IO.userError s!"unsupported native facets for {mod.name}"
    let args := mod.leancArgs ++ (if exporting then #["-DLEAN_EXPORTING"] else #[])
    let file := if exporting then mod.coExportFile else mod.coNoExportFile
    objects := objects.push (Json.arr #[toJson mod.name.toString, toJson mod.cFile,
      toJson file, toJson s!"traceArgs: {args}", toJson (pureHash args)])
  let lean := env.leanGithash
  let linkArgs := root.lib.linkArgs
  let exeArgs := exe.exeOnlyLinkArgs
  let platform := Platform.target
  let mut tail := #[toJson (s!"Lean {Lean.versionStringCore}, commit {lean}", pureHash lean),
    toJson (platform, pureHash platform)]
  if Platform.isOSX then
    let version := (← IO.getEnv "MACOSX_DEPLOYMENT_TARGET").getD "99.0"
    tail := tail.push <| toJson (s!"MACOSX_DEPLOYMENT_TARGET: {version}", pureHash version)
  return Json.mkObj [("root", toJson root.name.toString), ("file", toJson exe.file),
    ("objects", toJson objects), ("tail", toJson tail),
    ("link", toJson (s!"Module.moreLinkArgs: {linkArgs}", pureHash linkArgs)),
    ("exe", toJson (s!"LeanExe.exeOnlyLinkArgs: {exeArgs}", pureHash exeArgs))]

private def wireHeader (isModule : Bool) (imports : Array Import) : Json :=
  Json.arr #[toJson isModule, Json.arr (imports.map fun i =>
    Json.arr #[toJson i.module.toString, toJson i.isExported, toJson i.isMeta, toJson i.importAll])]

@[noinline] private unsafe def compiledHeader (path : FilePath) : IO (String × CompactedRegion) := do
  let (data, region) ← readModuleData path
  -- Serialize while the backing compacted region is live.
  return ((wireHeader data.isModule data.imports).compress, region)

/-- Read source and compiled imports together and serialize while the region is live. -/
@[noinline] private unsafe def scopeHeader (mod : Lake.Module) (env : Lake.Env)
    (source olean : FilePath) : IO (String × CompactedRegion) := do
  let h ← Lean.parseImports' (← IO.FS.readFile source) source.toString
  let (data, region) ← readModuleData olean
  if h.isModule != data.isModule || h.imports != data.imports then
    return ("null", region)
  let header := wireHeader data.isModule data.imports
  return ((Json.arr #[header, compilerConfig mod env data.isModule]).compress, region)

private def emit (text : String) : IO Unit := do
  let out ← IO.getStdout
  out.putStrLn text
  out.flush

private def readBatch (inputs : Array α) (read : α → IO β) (threshold : Nat) : IO (Array β) := do
  if inputs.size < threshold then return ← inputs.mapM read
  let width := (inputs.size + 3) / 4
  let mut tasks := #[]
  for index in [:4] do
    let start := index * width
    let group := inputs.extract start (start + width)
    tasks := tasks.push (← IO.asTask (group.mapM read) .dedicated)
  let mut results := #[]
  for task in tasks do
    results := results ++ (← IO.ofExcept task.get)
  return results

private def locateModule (pkgs : Array Package) (sp src : Lean.SearchPath) (name : Name) :
    IO (String × Option Lake.Module × Bool × Option FilePath × Option FilePath) := do
  let target := pkgs.findSome? (·.findTargetModule? name)
  let lib := pkgs.findSome? (·.findModule? name)
  let declared := target.map (·.leanFile)
  if let some m := lib then
    if let some t := target then
      unless m.leanFile == t.leanFile && m.oleanFile == t.oleanFile do
        throw <| IO.userError s!"ambiguous target and import paths for {name}"
  let source ← match declared with
    | some p => pure (some p)
    | none => src.findModuleWithExt "lean" name
  let found ← sp.findModuleWithExt "olean" name
  if let some m := target then
    if let some olean := found then
      unless (← IO.FS.realPath olean) == (← IO.FS.realPath m.oleanFile) do
        throw <| IO.userError s!"shadowed compiled module {name}: expected {m.oleanFile}, found {olean}"
  let location := (Json.mkObj [("workspace", toJson lib.isSome), ("target", toJson target.isSome),
    ("source", toJson source), ("olean", toJson found)]).compress
  return (location, target, lib.isSome, source, found)

private unsafe def scopedModule (pkgs : Array Package) (env : Lake.Env) (sp src : Lean.SearchPath)
    (query : String × Bool) : IO String := do
  let (name, required) := query
  let (location, target, member, source, found) ← locateModule pkgs sp src name.toName
  if let (some mod, some path, some olean) := (target, source, found) then
    if required || member then
      let canonical ← IO.FS.realPath path
      unless (← canonical.metadata).type == .file do
        throw <| IO.userError s!"missing source for module: {name}"
      let (header, region) ← scopeHeader mod env canonical (← IO.FS.realPath olean)
      region.free
      return "[" ++ location ++ "," ++ (toJson canonical).compress ++ "," ++ header ++ "]"
  return "[" ++ location ++ ",null,null]"

public unsafe def main (args : List String) : IO Unit := do
  let [dir, sysroot] := args | throw <| IO.userError "expected prepared workspace and toolchain directories"
  let sysroot := FilePath.mk sysroot
  let lean := {sysroot, githash := Lean.githash : LeanInstall}
  let lakeEnv ← (Lake.Env.compute (LakeInstall.ofLean lean) lean none).toIO IO.userError
  Lean.searchPathRef.set lakeEnv.leanSearchPath
  -- Initialize Lake TOML elaborators even when the first package has no Lean configuration.
  discard <| importModulesUsingCache #[{module := `Lake}] {} 1024
  let some (pkgs, configFiles, overrides) ← (preparedPackages dir lakeEnv).toBaseIO
    | throw <| IO.userError "could not read prepared package configuration"
  let sp : Lean.SearchPath := pkgs.toList.reverse.map (·.leanLibDir) ++ lakeEnv.leanPath
  let src : Lean.SearchPath := lakeEnv.leanSrcPath ++ [sysroot / "src/lean/lake", sysroot / "src/lean"]
  let exe := fun name => pkgs.findSome? (fun pkg => (pkg.findLeanExe? name).map (·.file))
  emit (Json.mkObj [("search_path", toJson sp), ("executable", toJson (exe `reportInspector)),
    ("discovery", toJson (exe `inputDiscovery))]).compress
  let stdin ← IO.getStdin
  repeat
    let line ← stdin.getLine
    if line.isEmpty then break
    let query : Array Json ← IO.ofExcept <| Json.parse line >>= fromJson?
    let some cmd := query[0]?.bind (·.getStr?.toOption)
      | throw <| IO.userError "invalid workspace query"
    if cmd == "configuration-files" then
      emit (toJson (configFiles, overrides)).compress
      continue
    if cmd == "hashes" then
      let binary : Array FilePath ← IO.ofExcept (fromJson? query[1]!)
      let text : Array FilePath ← IO.ofExcept (fromJson? query[2]!)
      let bh ← readBatch binary computeBinFileHash 64
      let th ← readBatch text computeTextFileHash 64
      emit (Json.arr #[toJson bh, toJson th]).compress
      continue
    if cmd == "scope-modules" then
      let names : Array (String × Bool) ← IO.ofExcept (fromJson? query[1]!)
      let rows ← readBatch names (scopedModule pkgs lakeEnv sp src) 16
      emit ("[" ++ String.intercalate "," rows.toList ++ "]")
      continue
    let arg ← IO.ofExcept query[1]!.getStr?
    if cmd == "native-config" then
      let some exe := pkgs.findSome? (·.findLeanExe? arg.toName)
        | throw <| IO.userError s!"no prepared executable {arg}"
      let imports : Array String ← IO.ofExcept (fromJson? query[2]!)
      emit (← nativeConfig pkgs lakeEnv exe (imports.map String.toName)).compress
    else if cmd == "compiler-config" then
      let some mod := pkgs.findSome? (·.findTargetModule? arg.toName)
        | throw <| IO.userError s!"no compiler configuration for {arg}"
      let mode ← IO.ofExcept query[2]!.getBool?
      emit (compilerConfig mod lakeEnv mode).compress
    else if cmd == "header" then
      let (json, region) ← compiledHeader arg
      emit json
      region.free
    else if cmd == "scope-header" then
      let source ← IO.ofExcept query[2]!.getStr?
      let olean ← IO.ofExcept query[3]!.getStr?
      let some mod := pkgs.findSome? (·.findTargetModule? arg.toName)
        | throw <| IO.userError s!"no compiler configuration for {arg}"
      let (json, region) ← scopeHeader mod lakeEnv source olean
      emit json
      region.free
    else if cmd == "lookup" then
      let (location, _) ← locateModule pkgs sp src arg.toName
      emit location
    else throw <| IO.userError s!"unknown workspace query: {cmd}"
