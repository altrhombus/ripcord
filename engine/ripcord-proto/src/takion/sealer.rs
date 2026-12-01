//! GMAC sealing of outgoing Takion packets, and verification of incoming control packets. Ported from
//! `ports/libripcord/takion/takion_control_sealer.c`; the offsets and rules match
//! `HalyardV1SessionCrypto.cs`, which records the capture evidence for each.
//!
//! One keystream offset is shared by control DATA, SACKs, loss reports and input packets: a byte count, each
//! packet advancing it by its length rounded up to 16. A second counter would repeat a position, and a
//! repeated position is a repeated GMAC nonce under one key.
//!
//! | Packet | Keystream offset | Tag | AAD zeroes |
//! |---|---|---|---|
//! | control | 9 | 5 | tag and keystream offset [V] |
//! | loss report | 11 | 7 | tag and keystream offset [V] |
//! | input | 4 | 8 | tag only, and the payload is CTR-encrypted first |
//!
//! Under the v2 control plane ([`Sealer::set_layout`]) the loss report is the 23-byte form (keystream
//! offset 19, tag 15) and input moves to keystream offset 12, tag 16, payload 20; control is unchanged
//! (`ps5-v2-control-plane.md` §8, [V] against our captures of the vendor client).

use crate::stream::layout::PacketLayout;
use crate::stream::packet_crypto::PacketCrypto;

pub const CONTROL_TAG_OFFSET: usize = 5;
pub const CONTROL_KEYSTREAM_OFFSET_AT: usize = 9;
pub const LOSS_REPORT_TAG_OFFSET: usize = 7;
pub const LOSS_REPORT_KEYSTREAM_OFFSET_AT: usize = 11;
pub const INPUT_KEYSTREAM_OFFSET_AT: usize = 4;
pub const INPUT_TAG_OFFSET: usize = 8;
pub const LOSS_REPORT_SIZE: usize = 15;

/// The send direction's sealer.
pub struct Sealer {
    crypto: PacketCrypto,
    keystream_offset: u64,
    layout: PacketLayout,
}

impl Sealer {
    pub fn new(aes_key: &[u8; 16], base_iv: &[u8; 16]) -> Self {
        Self { crypto: PacketCrypto::new(aes_key, base_iv), keystream_offset: 0, layout: PacketLayout::V1 }
    }

    /// Where the loss report and input keep their fields from now on. The .NET client's v2 path sealed
    /// v2 sessions' loss reports and input at the v1 places, or (its loss report being 15 bytes, its input
    /// header 12) not at all.
    pub fn set_layout(&mut self, layout: PacketLayout) {
        self.layout = layout;
    }

    pub fn layout(&self) -> PacketLayout {
        self.layout
    }

    pub fn keystream_offset(&self) -> u64 {
        self.keystream_offset
    }

    /// Reserves this packet's position and writes it (low 32 bits, big-endian) at `keystream_offset_at`.
    fn reserve(&mut self, packet: &mut [u8], keystream_offset_at: usize) -> u64 {
        let keystream_offset = self.keystream_offset;
        self.keystream_offset += packet.len().next_multiple_of(16) as u64;
        packet[keystream_offset_at..keystream_offset_at + 4]
            .copy_from_slice(&(keystream_offset as u32).to_be_bytes());
        keystream_offset
    }

    fn seal_at(&mut self, packet: &mut [u8], tag_offset: usize, keystream_offset_at: usize) {
        // Too short to hold the fields: left alone, and no position is spent.
        if packet.len() < keystream_offset_at + 4 {
            return;
        }
        let keystream_offset = self.reserve(packet, keystream_offset_at);
        self.crypto.seal(keystream_offset, packet, tag_offset, true);
    }

    /// A control packet (DATA or SACK).
    pub fn seal_control(&mut self, packet: &mut [u8]) {
        self.seal_at(packet, CONTROL_TAG_OFFSET, CONTROL_KEYSTREAM_OFFSET_AT);
    }

    /// A loss report. Under v2 one shorter than the 23-byte form is left alone, as .NET's v2 sealer leaves a
    /// 15-byte report; the engine builds a v2 session's with [`loss_report_v2`]. Under v1 the rule is the C
    /// core's and .NET's, unchanged, which `ripcord-diff` holds byte for byte.
    pub fn seal_loss_report(&mut self, packet: &mut [u8]) {
        let l = self.layout;
        if l == PacketLayout::V2 && packet.len() < l.loss_report_length() {
            return;
        }
        self.seal_at(packet, l.loss_report_tag_offset(), l.loss_report_keystream_offset_at());
    }

    /// A controller-input packet: encrypts `packet[payload_offset..]` with AES-CTR, then seals the
    /// ciphertext with the tag-only AAD rule. A plaintext payload is faithfully decrypted by the console
    /// into noise, having passed authentication. Under v2 a payload offset inside the header is refused,
    /// since encrypting it would overwrite the tag. Under v1 the rule is the C core's and .NET's, unchanged,
    /// which `ripcord-diff` holds byte for byte; the engine's own writer never passes such an offset.
    pub fn seal_input(&mut self, packet: &mut [u8], payload_offset: usize) {
        let l = self.layout;
        let refused = match l {
            PacketLayout::V1 => packet.len() < INPUT_TAG_OFFSET + 4 || payload_offset > packet.len(),
            PacketLayout::V2 => {
                let header = l.input_header_length();
                packet.len() < header || payload_offset < header || payload_offset > packet.len()
            }
        };
        if refused {
            return;
        }
        let keystream_offset = self.reserve(packet, l.input_keystream_offset_at());
        self.crypto.crypt_payload(keystream_offset, &mut packet[payload_offset..]);
        self.crypto.seal(keystream_offset, packet, l.input_tag_offset(), false);
    }
}

/// The receive direction's control verifier. The keystream offset is read from the packet: the sender says
/// where it is, and the tag makes being told safe. Failures are counted, because the useful question on a
/// new platform is what proportion fails, not whether one did.
pub struct Verifier {
    crypto: PacketCrypto,
    pub checked: u64,
    pub failed: u64,
}

impl Verifier {
    pub fn new(aes_key: &[u8; 16], base_iv: &[u8; 16]) -> Self {
        Self { crypto: PacketCrypto::new(aes_key, base_iv), checked: 0, failed: 0 }
    }

    /// Whether the packet's tag is good. Too short to carry the fields is a failure, never a pass.
    pub fn check(&mut self, packet: &[u8]) -> bool {
        self.checked += 1;
        let ok = packet.len() >= CONTROL_KEYSTREAM_OFFSET_AT + 4 && {
            let keystream_offset = u32::from_be_bytes(
                packet[CONTROL_KEYSTREAM_OFFSET_AT..CONTROL_KEYSTREAM_OFFSET_AT + 4].try_into().unwrap(),
            );
            self.crypto.verify(u64::from(keystream_offset), packet, CONTROL_TAG_OFFSET, true)
        };
        if !ok {
            self.failed += 1;
        }
        ok
    }
}

/// One loss report: base type 5, received at 3 and lost at 5 as big-endian u16s that
/// saturate rather than wrap. [V] layout; the lost field's meaning is [X]. Sealed by [`Sealer`].
pub fn loss_report(received: u64, lost: u64) -> [u8; LOSS_REPORT_SIZE] {
    let mut p = [0u8; LOSS_REPORT_SIZE];
    p[0] = 0x05;
    p[3..5].copy_from_slice(&(received.min(0xFFFF) as u16).to_be_bytes());
    p[5..7].copy_from_slice(&(lost.min(0xFFFF) as u16).to_be_bytes());
    p
}

/// The v2 loss report's 23 bytes, from our own captures (the lab notebook's `session8` map, and the
/// vendor client's v2 sessions): base type 5, a u16 sequence at 1 [W], a u16 90 kHz timestamp at 3 [W], a
/// u32 at 5 that only climbs and a u32 at 9 that counts per interval [W], two unread bytes at 13, then the
/// tag at 15 and keystream offset at 19 the sealer fills. What the two counters count is [X]: they are
/// written here as the session's cumulative lost units and this interval's received units, the closest
/// reading of their behaviour, and saturate rather than wrap.
pub fn loss_report_v2(sequence: u16, timestamp_90khz: u16, cumulative_lost: u64, received: u64) -> [u8; 23] {
    let mut p = [0u8; 23];
    p[0] = 0x05;
    p[1..3].copy_from_slice(&sequence.to_be_bytes());
    p[3..5].copy_from_slice(&timestamp_90khz.to_be_bytes());
    p[5..9].copy_from_slice(&(cumulative_lost.min(u64::from(u32::MAX)) as u32).to_be_bytes());
    p[9..13].copy_from_slice(&(received.min(u64::from(u32::MAX)) as u32).to_be_bytes());
    p
}

#[cfg(test)]
mod tests {
    use super::*;

    const KEY: [u8; 16] =
        [0x00, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xaa, 0xbb, 0xcc, 0xdd, 0xee, 0xff];
    const IV: [u8; 16] =
        [0x0f, 0x1e, 0x2d, 0x3c, 0x4b, 0x5a, 0x69, 0x78, 0x87, 0x96, 0xa5, 0xb4, 0xc3, 0xd2, 0xe1, 0xf0];

    /// The cases `stream_crypto_test.c`'s sealer, verifier and loss-report checks pin.
    #[test]
    fn positions_advance_by_block_aligned_length_across_packet_kinds() {
        let mut s = Sealer::new(&KEY, &IV);
        let mut p = [0xa5u8; 40];
        s.seal_control(&mut p);
        assert_eq!(&p[9..13], &[0; 4], "the first packet seals at 0");
        assert_ne!(&p[5..9], &[0xa5; 4]);
        assert_eq!(s.keystream_offset(), 48, "40 rounds up to 48");
        s.seal_control(&mut [0xa5; 32]);
        assert_eq!(s.keystream_offset(), 80, "an exact multiple is not padded");
        let mut c = loss_report(351, 7);
        assert_eq!(&c[..7], &[0x05, 0, 0, 0x01, 0x5f, 0, 7]);
        s.seal_loss_report(&mut c);
        assert_eq!(s.keystream_offset(), 96, "a loss report spends the same counter");
        let mut tiny = [0x3cu8; 8];
        s.seal_control(&mut tiny);
        assert_eq!((tiny, s.keystream_offset()), ([0x3c; 8], 96), "too short: untouched, nothing spent");
        assert_eq!(&loss_report(70_000, 70_000)[3..7], &[0xff; 4], "saturates");
    }

    /// The v2 offsets (§8): the 23-byte loss report and the 20-byte input header, sharing one keystream
    /// offset with control, each verifiable where the console reads it.
    #[test]
    fn v2_seals_the_loss_report_and_input_where_v2_reads_them() {
        let mut s = Sealer::new(&KEY, &IV);
        s.set_layout(PacketLayout::V2);
        let mut peer = PacketCrypto::new(&KEY, &IV);

        let mut short = loss_report(1, 2);
        s.seal_loss_report(&mut short);
        assert_eq!((short, s.keystream_offset()), (loss_report(1, 2), 0), "the 15-byte form is not v2's");

        let mut control = [0x11u8; 32];
        s.seal_control(&mut control);
        let mut report = loss_report_v2(3, 19_440, 0, 351);
        assert_eq!(&report[..13], &[0x05, 0, 3, 0x4b, 0xf0, 0, 0, 0, 0, 0, 0, 0x01, 0x5f]);
        s.seal_loss_report(&mut report);
        assert_eq!(&report[19..23], &32u32.to_be_bytes(), "after control's 32 bytes");
        assert!(peer.verify(32, &report, 15, true));

        let plain: Vec<u8> = (0..36u8).collect();
        let mut input = plain.clone();
        s.seal_input(&mut input, 12);
        assert_eq!(input, plain, "a payload inside the v2 header is refused");
        s.seal_input(&mut input, 20);
        assert_eq!(&input[12..16], &64u32.to_be_bytes(), "after the report's 23 bytes, rounded to 32");
        assert!(peer.verify(64, &input, 16, false));
        peer.crypt_payload(64, &mut input[20..]);
        assert_eq!(input[20..], plain[20..]);
        assert_eq!(s.keystream_offset(), 112);
    }

    #[test]
    fn the_verifier_is_the_sealer_read_backwards() {
        let (mut s, mut v) = (Sealer::new(&KEY, &IV), Verifier::new(&KEY, &IV));
        let mut p = [0x5au8; 40];
        s.seal_control(&mut p);
        assert!(v.check(&p));
        p[39] ^= 1;
        assert!(!v.check(&p), "an altered byte");
        p[39] ^= 1;
        p[12] ^= 0x10;
        assert!(!v.check(&p), "a forged keystream offset");
        assert!(!v.check(&[0x3c; 8]), "too short to authenticate");
        assert_eq!((v.checked, v.failed), (4, 3));
        let mut other = Verifier::new(&[0xff; 16], &IV);
        p[12] ^= 0x10;
        assert!(!other.check(&p), "the wrong direction's key");
    }
}
