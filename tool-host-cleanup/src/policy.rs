#![allow(unexpected_cfgs)]
#[cfg(not(verus_keep_ghost))]
use verus_builtin_macros::verus;
#[cfg(verus_keep_ghost)]
use vstd::prelude::*;

verus! {
pub fn sshx_entry(name: &[u8]) -> (selected: bool)
    ensures selected <==> name.len() == 24 && forall|i: int| 0 <= i < name.len() ==>
        (48 <= #[trigger] name@[i] <= 57 || 97 <= name@[i] <= 102),
{
    if name.len() != 24 { return false; }
    let mut i = 0;
    while i < name.len()
        invariant i <= name.len(),
            forall|k: int| 0 <= k < i ==>
                (48 <= #[trigger] name@[k] <= 57 || 97 <= name@[k] <= 102),
        decreases name.len() - i,
    {
        let b = name[i];
        if !(48 <= b && b <= 57 || 97 <= b && b <= 102) { return false; }
        i += 1;
    }
    true
}

/// The caller obtains UID, device, flags and modification time from lstat.
pub fn entry_refusal(owned: bool, same_device: bool, protected_flags: bool, recent: bool)
    -> (reason: Option<&'static str>)
    ensures
        reason.is_none() == (owned && same_device && !protected_flags && !recent),
        !owned ==> reason == Some("not_owned"),
        owned && !same_device ==> reason == Some("mount"),
        owned && same_device && protected_flags ==> reason == Some("protected_flag"),
        owned && same_device && !protected_flags && recent ==> reason == Some("recent"),
{
    if !owned { Some("not_owned") }
    else if !same_device { Some("mount") }
    else if protected_flags { Some("protected_flag") }
    else if recent { Some("recent") }
    else { None }
}

pub fn same_entry(expected_device: u64, expected_inode: u64, expected_mode: u32,
    actual_device: u64, actual_inode: u64, actual_mode: u32) -> (matches: bool)
    ensures matches == (expected_device == actual_device && expected_inode == actual_inode
        && (expected_mode & 61440u32) == (actual_mode & 61440u32)),
{
    expected_device == actual_device && expected_inode == actual_inode
        && (expected_mode & 61440u32) == (actual_mode & 61440u32)
}

fn mode_is(mode: &[u8], expected: &[u8; 6]) -> (same: bool)
    ensures same == (mode@ == expected@),
{
    if mode.len() != 6 { return false; }
    let mut i = 0;
    while i < 6
        invariant i <= 6, mode.len() == 6,
            forall|j: int| 0 <= j < i ==> #[trigger] mode@[j] == expected@[j],
        decreases 6 - i,
    {
        if mode[i] != expected[i] { return false; }
        i += 1;
    }
    assert(mode@ =~= expected@);
    true
}

pub fn retained_blob_mode(mode: &[u8]) -> (blob: bool)
    ensures blob == (mode@ == b"100644"@ || mode@ == b"100755"@ || mode@ == b"120000"@),
{
    mode_is(mode, b"100644") || mode_is(mode, b"100755") || mode_is(mode, b"120000")
}

pub fn sweep_succeeded(worktree_exit: i32, inventory_failed: bool, item_failed: bool)
    -> (success: bool)
    ensures success == (worktree_exit == 0 && !inventory_failed && !item_failed),
{
    worktree_exit == 0 && !inventory_failed && !item_failed
}
}
