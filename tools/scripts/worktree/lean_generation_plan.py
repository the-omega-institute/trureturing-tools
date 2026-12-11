"""Hash the selected compiler inputs in the release format."""
import hashlib
import json

import lean_artifact_inventory as inventory


def digest(value):
    encoded = json.dumps(value, sort_keys=True, separators=(",", ":")).encode()
    return hashlib.sha256(encoded).hexdigest()


def file_digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def module_settings(config, name):
    # A different project's library root or executable test driver does not change
    # Lake's compiler arguments for this library. Keep unknown package/target options.
    settings = {key: value for key, value in config.items()
                if key not in {"lean_lib", "lean_exe", "defaultTargets", "testDriver", "lintDriver", "keywords"}}

    def owns(lib):
        patterns = inventory.library_globs(lib)
        return any(inventory.matches_module_glob(name, p) for p in patterns) or any(
            name == r or name.startswith(r + ".") for r in inventory.library_roots(lib))

    # The selectors decide whether these settings apply; adding another selected
    # module within the same library changes no already-owned compiler command.
    settings["lean_lib"] = [{key: value for key, value in lib.items() if key not in {"roots", "globs"}}
                            for lib in config.get("lean_lib", []) if owns(lib)]
    settings["lean_exe"] = [exe for exe in config.get("lean_exe", []) if exe.get("root", exe["name"]) == name]
    return settings
