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
private def preparedPackage (cfg : LoadConfig) : LogIO Package := do
  let ⟨cfg, lang⟩ ← resolveConfigFile cfg.pkgName.toString cfg
  let config ← match cfg.configLang?.get lang with
    | .toml => loadTomlConfig cfg
    | .lean => do
      let file := cfg.configDir / cfg.configFile.fileName.get! |>.withExtension "olean"
      let handle ← IO.FS.Handle.mk (file.addExtension "trace") .read
      handle.lock (exclusive := false)
      let trace : ConfigTrace ← IO.ofExcept <| fromJson? (← IO.ofExcept (Json.parse (← handle.readToEnd)))
      unless trace.idx == cfg.pkgIdx && trace.name == cfg.pkgName &&
          trace.configHash == (← computeTextFileHash cfg.configFile) &&
          trace.platform == System.Platform.target && trace.leanHash == cfg.lakeEnv.leanGithash do
        error s!"stale prepared configuration for {cfg.configFile}"
      let env ← importConfigFileCore file cfg.leanOpts
      LakefileConfig.loadFromEnv env cfg.leanOpts
  return mkPackage cfg config

private def preparedPackages (dir : FilePath) (lakeEnv : Lake.Env) : LogIO (Array Package) := do
  let root ← preparedPackage {wsDir := dir, pkgDir := dir, lakeEnv}
  let manifest ← Manifest.load root.manifestFile
  let entries := manifest.packages ++ (← Manifest.tryLoadEntries (root.lakeDir / "package-overrides.json"))
  let byName := entries.foldl (fun map entry => map.insert entry.name entry) (mkNameMap _)
  let packagesDir := dir / manifest.packagesDir?.getD root.relPkgsDir
  let mut pkgs := #[root]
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
      pkgs := pkgs.push (← preparedPackage cfg)
  return pkgs

/-- Inputs used by Lake's Module.recFetchPreSetup for the default build options. -/
private def compilerConfig (mod : Lake.Module) (env : Lake.Env) (modern : Bool) : Json :=
  let optionHash := mod.leanOptions.values.foldl (init := Hash.nil) fun hash name value =>
    hash.mix (pureHash s!"-D{name}={value.asCliFlagValue}")
  let platform := if mod.platformIndependent == some false then
    some (pureHash System.Platform.target) else none
  Json.arr #[toJson platform, toJson #[pureHash env.leanGithash, optionHash, pureHash modern,
    pureHash mod.name, pureHash mod.pkg.id?, pureHash mod.leanArgs]]

private def wireHeader (isModule : Bool) (imports : Array Import) : Json :=
  Json.arr #[toJson isModule, Json.arr (imports.map fun i =>
    Json.arr #[toJson i.module.toString, toJson i.isExported, toJson i.isMeta, toJson i.importAll])]

@[noinline] private unsafe def compiledHeader (path : FilePath) : IO (String × CompactedRegion) := do
  let (data, region) ← readModuleData path
  -- Serialize while the backing compacted region is live.
  return ((wireHeader data.isModule data.imports).compress, region)

private def emit (text : String) : IO Unit := do
  let out ← IO.getStdout
  out.putStrLn text
  out.flush

public unsafe def main (args : List String) : IO Unit := do
  let [dir, sysroot] := args | throw <| IO.userError "expected prepared workspace and toolchain directories"
  let sysroot := FilePath.mk sysroot
  let lean := {sysroot, githash := Lean.githash : LeanInstall}
  let lakeEnv ← (Lake.Env.compute (LakeInstall.ofLean lean) lean none).toIO IO.userError
  Lean.searchPathRef.set lakeEnv.leanSearchPath
  -- Initialize Lake TOML elaborators even when the first package has no Lean configuration.
  discard <| importModulesUsingCache #[{module := `Lake}] {} 1024
  let some pkgs ← (preparedPackages dir lakeEnv).toBaseIO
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
    if cmd == "hashes" then
      let binary : Array FilePath ← IO.ofExcept (fromJson? query[1]!)
      let text : Array FilePath ← IO.ofExcept (fromJson? query[2]!)
      let bh ← binary.mapM computeBinFileHash
      let th ← text.mapM computeTextFileHash
      emit (Json.arr #[toJson bh, toJson th]).compress
      continue
    let arg ← IO.ofExcept query[1]!.getStr?
    if cmd == "compiler-config" then
      let some mod := pkgs.findSome? (·.findTargetModule? arg.toName)
        | throw <| IO.userError s!"no compiler configuration for {arg}"
      let mode ← IO.ofExcept query[2]!.getBool?
      emit (compilerConfig mod lakeEnv mode).compress
    else if cmd == "header" then
      let (json, region) ← compiledHeader arg
      emit json
      region.free
    else if cmd == "source-header" then
      let h ← Lean.parseImports' (← IO.FS.readFile arg) arg
      emit (wireHeader h.isModule h.imports).compress
    else if cmd == "lookup" then
      let name := arg.toName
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
      emit (Json.mkObj [("workspace", toJson lib.isSome), ("target", toJson target.isSome), ("source", toJson source),
        ("olean", toJson found)]).compress
    else throw <| IO.userError s!"unknown workspace query: {cmd}"
