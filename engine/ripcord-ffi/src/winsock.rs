//! Windows socket setup that `ripcord-net` cannot do itself, because it forbids `unsafe`: switching off
//! `SIO_UDP_CONNRESET` on every UDP socket a session opens (`ripcord_net::UdpSetup` says why).
//!
//! Why here, of the routes there were:
//!
//! - **`socket2`** is already the engine's socket crate, but 0.6 has no setter for this option and no
//!   general ioctl, so it cannot do it without `unsafe` of our own anyway.
//! - **The host supplying configured sockets** would need a new callback in the ABI for a session that
//!   opens its sockets on demand (`Io::UdpOpen`), and every Windows host would have to remember the call.
//! - **A narrow helper in the one crate that may use `unsafe`**: one `WSAIoctl` on a socket the session
//!   owns, through `windows-sys`, which `socket2` already brings in with the same feature, so the
//!   dependency graph does not change. This is the route taken.

use std::io;
use std::net::UdpSocket;
use std::os::windows::io::AsRawSocket;

use windows_sys::Win32::Networking::WinSock::{SIO_UDP_CONNRESET, SOCKET, SOCKET_ERROR, WSAIoctl};

/// Tells Windows not to report an ICMP port-unreachable as a failed receive on `socket`. The same call
/// the dotnet client's `UdpChannel` makes with `IOControl`: the input is a 32-bit FALSE.
pub(crate) fn disable_udp_connreset(socket: &UdpSocket) -> io::Result<()> {
    let off: u32 = 0;
    let mut returned: u32 = 0;
    // SAFETY: `socket` is a live, bound socket for the whole call (borrowed); the input buffer is `off`,
    // four readable bytes that outlive the call; there is no output buffer; `returned` is writable; and the
    // call is synchronous (no OVERLAPPED, no completion routine), so nothing is retained after it returns.
    let rc = unsafe {
        WSAIoctl(
            socket.as_raw_socket() as SOCKET,
            SIO_UDP_CONNRESET,
            (&off as *const u32).cast(),
            size_of::<u32>() as u32,
            std::ptr::null_mut(),
            0,
            &mut returned,
            std::ptr::null_mut(),
            None,
        )
    };
    if rc == SOCKET_ERROR { Err(io::Error::last_os_error()) } else { Ok(()) }
}

#[cfg(test)]
mod tests {
    //! The dotnet client's `UdpChannelResetTests`, in Rust. Loopback produces the real thing: send to a
    //! port nothing listens on, and Windows reports it back to the sender. Nothing leaves the machine.

    use super::*;
    use std::time::Duration;

    /// A port that was open a moment ago and is closed now.
    fn closed_port() -> u16 {
        UdpSocket::bind("127.0.0.1:0").unwrap().local_addr().unwrap().port()
    }

    /// Sends to a closed port, lets the ICMP report land, then has a peer send 0x42; returns what the first
    /// receive on `socket` saw.
    fn after_a_port_unreachable(socket: &UdpSocket) -> io::Result<Vec<u8>> {
        socket.set_read_timeout(Some(Duration::from_secs(5))).unwrap();
        socket.send_to(&[1], ("127.0.0.1", closed_port())).unwrap();
        std::thread::sleep(Duration::from_millis(100));
        let peer = UdpSocket::bind("127.0.0.1:0").unwrap();
        peer.send_to(&[0x42], socket.local_addr().unwrap()).unwrap();
        let mut buf = [0u8; 16];
        socket.recv_from(&mut buf).map(|(n, _)| buf[..n].to_vec())
    }

    #[test]
    fn a_port_unreachable_does_not_fail_the_next_receive() {
        let socket = UdpSocket::bind("127.0.0.1:0").unwrap();
        disable_udp_connreset(&socket).unwrap();
        assert_eq!(after_a_port_unreachable(&socket).unwrap(), [0x42]);
    }

    /// The control: without the call, the same sequence fails the receive, so the test above is testing
    /// something.
    #[test]
    fn without_it_the_next_receive_fails() {
        let socket = UdpSocket::bind("127.0.0.1:0").unwrap();
        let first = after_a_port_unreachable(&socket);
        assert_eq!(first.map_err(|e| e.kind()), Err(io::ErrorKind::ConnectionReset));
    }
}
