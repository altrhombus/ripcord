//! The encrypted /sess/ctrl header fields: their plaintexts and their counters.
//!
//! One counter per connection: RP-Auth 0, RP-Did 1, RP-OSType 2, RP-StartBitrate 3, and on PS5 only
//! RP-StreamingType 4. Anything encrypted later on the same connection, the login passcode first, continues
//! from there. Restarting it reuses an IV.

use crate::halyard::control::ControlField;

pub const COUNTER_AUTH: u64 = 0;
pub const COUNTER_DID: u64 = 1;
pub const COUNTER_OS_TYPE: u64 = 2;
pub const COUNTER_START_BITRATE: u64 = 3;
pub const COUNTER_STREAMING_TYPE: u64 = 4;
/// The console's own frames on the channel start at 1.
pub const COUNTER_CONSOLE_START: u64 = 1;
/// The console's `RP-Server-Type` in the /sess/ctrl answer is sealed at its counter 0.
pub const COUNTER_SERVER_TYPE: u64 = 0;

/// `RP-Server-Type` of a PS4 that is not a Pro [W]; a Pro answered 1 and a PS5 2 (§2.1).
pub const SERVER_TYPE_PS4: u8 = 0;

/// The value of a decoded `RP-Server-Type`: 16 bytes, the first the type and the rest zero. Anything else
/// is not read.
pub fn server_type(field: &ControlField, mut sealed: Vec<u8>) -> Option<u8> {
    field.decrypt(COUNTER_SERVER_TYPE, &mut sealed);
    (sealed.len() == 16 && sealed[1..].iter().all(|&b| b == 0)).then(|| sealed[0])
}

/// Where the login passcode lands: after the headers actually sent. PS5 sends five (0 to 4), so 5; PS4
/// sends four, so 4. [C] from a hook on our own vendor client's field cipher.
pub fn login_pin_counter(is_ps5: bool) -> u64 {
    if is_ps5 { 5 } else { COUNTER_STREAMING_TYPE }
}

/// RP-Auth: the registration key, zero-padded or truncated to 16 bytes.
pub fn auth_plaintext(registration_key: &[u8]) -> [u8; 16] {
    let mut out = [0u8; 16];
    let n = registration_key.len().min(16);
    out[..n].copy_from_slice(&registration_key[..n]);
    out
}

const DEVICE_ID_HEADER: [u8; 10] = [0x00, 0x18, 0x00, 0x00, 0x00, 0x07, 0x00, 0x40, 0x00, 0x80];

/// RP-Did: be16(24) and four u16 BE header words (0, 7, 0x40, 0x80), up to 16 bytes of device id, zero
/// padding to 32. From our own binary (`FUN_101e0d20`).
pub fn did_plaintext(device_id: &[u8]) -> [u8; 32] {
    let mut out = [0u8; 32];
    out[..10].copy_from_slice(&DEVICE_ID_HEADER);
    let n = device_id.len().min(16);
    out[10..10 + n].copy_from_slice(&device_id[..n]);
    out
}

/// RP-OSType: `Win<major>.<minor>` and its terminating NUL, which is part of the field.
pub fn os_type_plaintext(major: i32, minor: i32) -> Vec<u8> {
    let mut v = format!("Win{major}.{minor}").into_bytes();
    v.push(0);
    v
}

/// RP-StartBitrate and RP-StreamingType: a little-endian i32.
pub fn int32le_plaintext(value: i32) -> [u8; 4] {
    value.to_le_bytes()
}

#[cfg(all(test, feature = "interop-constants"))]
mod tests {
    use super::*;

    #[test]
    fn a_server_type_is_one_byte_and_fifteen_zeros_at_the_consoles_counter_0() {
        let field = ControlField::new(&[3; 16], &[4; 16], 2, 1).unwrap();
        let seal = |plain: [u8; 16], counter| {
            let mut sealed = plain.to_vec();
            field.encrypt(counter, &mut sealed);
            sealed
        };
        let mut pro = [0u8; 16];
        pro[0] = 1;

        assert_eq!(server_type(&field, seal([0; 16], COUNTER_SERVER_TYPE)), Some(SERVER_TYPE_PS4));
        assert_eq!(server_type(&field, seal(pro, COUNTER_SERVER_TYPE)), Some(1));
        assert_eq!(server_type(&field, seal(pro, 1)), None);
        assert_eq!(server_type(&field, vec![0; 4]), None);
    }
}
