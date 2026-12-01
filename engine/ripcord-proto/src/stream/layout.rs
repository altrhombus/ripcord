//! Where each authenticated packet keeps its tag, its keystream offset and its payload, per control-plane
//! scheme. v1 is `docs/protocol/ps5-remoteplay-v1-spec.md`; v2 is `ps5-v2-control-plane.md` §8, whose
//! packets are v1's with the headers moved. The GMAC, its rotation, the CTR rule and the FEC are the same
//! in both (§8, [V]); only the offsets change.
//!
//! | Packet | v1: tag, keystream offset, payload | v2 |
//! |---|---|---|
//! | A/V (console to client) | 10, 14, 18 + prefix | 18, 22, 26 + prefix [V] |
//! | control (both ways) | 5, 9 | 5, 9 [V] |
//! | loss report | 7, 11; 15 bytes | 15, 19; 23 bytes [V] |
//! | input | 8, 4, 12 | 16, 12, 20 [V] |
//!
//! The .NET client's v2 path kept the v1 offsets for A/V receive, sent the 15-byte loss report, and wrote
//! input with the v1 header: three defects the engine avoids by asking this type, never a constant.

/// The packet layout a session runs: v1 unless the session runs the v2 control plane.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Hash)]
pub enum PacketLayout {
    #[default]
    V1,
    V2,
}

impl PacketLayout {
    /// The A/V header before the type-specific prefix: 18 bytes in v1, 26 in v2.
    pub const fn av_header_length(self) -> usize {
        match self {
            Self::V1 => 18,
            Self::V2 => 26,
        }
    }

    /// The A/V packet's 4-byte GMAC tag.
    pub const fn av_tag_offset(self) -> usize {
        match self {
            Self::V1 => 10,
            Self::V2 => 18,
        }
    }

    /// The A/V packet's big-endian u32 keystream offset.
    pub const fn av_keystream_offset_at(self) -> usize {
        match self {
            Self::V1 => 14,
            Self::V2 => 22,
        }
    }

    /// The loss report's whole length: the 15-byte form in v1, the 23-byte form in v2.
    pub const fn loss_report_length(self) -> usize {
        match self {
            Self::V1 => 15,
            Self::V2 => 23,
        }
    }

    pub const fn loss_report_tag_offset(self) -> usize {
        match self {
            Self::V1 => 7,
            Self::V2 => 15,
        }
    }

    pub const fn loss_report_keystream_offset_at(self) -> usize {
        match self {
            Self::V1 => 11,
            Self::V2 => 19,
        }
    }

    /// The input packet's header, which is also where its encrypted payload starts.
    pub const fn input_header_length(self) -> usize {
        match self {
            Self::V1 => 12,
            Self::V2 => 20,
        }
    }

    pub const fn input_keystream_offset_at(self) -> usize {
        match self {
            Self::V1 => 4,
            Self::V2 => 12,
        }
    }

    pub const fn input_tag_offset(self) -> usize {
        match self {
            Self::V1 => 8,
            Self::V2 => 16,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::PacketLayout::{V1, V2};

    #[test]
    fn v2_moves_each_header_and_nothing_overlaps() {
        assert_eq!(V2.av_tag_offset() - V1.av_tag_offset(), 8, "A/V moved 8 bytes later");
        for l in [V1, V2] {
            assert!(l.av_tag_offset() + 4 <= l.av_keystream_offset_at());
            assert!(l.av_keystream_offset_at() + 4 <= l.av_header_length());
            assert!(l.loss_report_keystream_offset_at() + 4 <= l.loss_report_length());
            let input_fields = [l.input_tag_offset(), l.input_keystream_offset_at()];
            assert!(input_fields.iter().all(|&o| o + 4 <= l.input_header_length()));
        }
        assert_eq!((V2.loss_report_length(), V2.input_header_length()), (23, 20));
    }
}
