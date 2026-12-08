use trureturing_host_cleanup::policy::{entry_refusal, sshx_entry, sweep_succeeded};

#[test]
fn refuse_each_missing_observation_and_propagate_independent_failures() {
    for mask in 0..16 {
        let owned = mask & 1 != 0;
        let same_device = mask & 2 != 0;
        let flags = mask & 4 != 0;
        let recent = mask & 8 != 0;
        assert_eq!(
            entry_refusal(owned, same_device, flags, recent).is_none(),
            owned && same_device && !flags && !recent
        );
    }
    for exit in [0, 1, 74] {
        for inventory in [true, false] {
            for item in [true, false] {
                assert_eq!(
                    sweep_succeeded(exit, inventory, item),
                    exit == 0 && !inventory && !item
                );
            }
        }
    }
    assert!(sshx_entry(b"0a1b2c3d4e5f0a1b2c3d4e5f"));
    assert!(!sshx_entry(b"0a1b2c3d4e5f0a1b2c3d4e5F"));
    assert!(!sshx_entry(b"0a1b2c3d4e5f"));
}
