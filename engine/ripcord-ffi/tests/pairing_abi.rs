//! Discovery, wake, the account id, the account seed and PIN registration, through the C ABI.
#![cfg(feature = "test-support")]

use std::ffi::c_void;

use ripcord::*;

extern "C" fn fill(_user: *mut c_void, out: *mut u8, length: usize) -> bool {
    for i in 0..length {
        // SAFETY: `out` valid for `length` bytes.
        unsafe { *out.add(i) = (i as u8).wrapping_mul(13).wrapping_add(5) };
    }
    true
}

extern "C" fn refuse(_user: *mut c_void, _out: *mut u8, _length: usize) -> bool {
    false
}

fn text(b: &[u8]) -> String {
    String::from_utf8_lossy(&b[..b.iter().position(|&c| c == 0).unwrap_or(b.len())]).into_owned()
}

#[test]
fn discovery_and_wake() {
    let (mut buf, mut n, mut port, mut source) = ([0u8; 256], 0usize, 0u16, 0u16);
    // SAFETY: valid buffers throughout.
    unsafe {
        assert_eq!(
            ripcord_discovery_probe(true, buf.as_mut_ptr(), buf.len(), &mut n, &mut port),
            RipcordStatus::Ok
        );
        assert!(buf[..n].starts_with(b"SRCH * HTTP/1.1"));
        assert_eq!(port, 9302);

        let reply = b"HTTP/1.1 620 Server Standby\r\nhost-id:ABCDEF\r\nhost-type:PS5\r\nhost-name:Living Room\r\nsystem-version:09000000\r\nhost-request-port:997\r\n";
        let mut c: RipcordDiscoveredConsole = std::mem::zeroed();
        assert_eq!(ripcord_discovery_parse(reply.as_ptr(), reply.len(), &mut c), RipcordStatus::Ok);
        assert_eq!(text(&c.host_id), "ABCDEF");
        assert_eq!(text(&c.host_name), "Living Room");
        assert!(!c.is_awake);
        assert_eq!(c.request_port, 997);
        assert_eq!(ripcord_discovery_parse(b"nope".as_ptr(), 4, &mut c), RipcordStatus::Rejected);

        let key = b"fffffffe";
        assert_eq!(
            ripcord_wake_payload(
                true,
                key.as_ptr(),
                key.len(),
                buf.as_mut_ptr(),
                buf.len(),
                &mut n,
                &mut port,
                &mut source
            ),
            RipcordStatus::Ok
        );
        let payload = String::from_utf8_lossy(&buf[..n]).into_owned();
        assert!(payload.contains("user-credential:-2\n"), "signed, as C writes it: {payload}");
        assert_eq!(port, 9302);
        assert_eq!(source, ripcord_proto::discovery::PS5.wake_source_port);
        let bad = b"not hex";
        assert_eq!(
            ripcord_wake_payload(
                true,
                bad.as_ptr(),
                bad.len(),
                buf.as_mut_ptr(),
                buf.len(),
                &mut n,
                &mut port,
                &mut source
            ),
            RipcordStatus::Rejected
        );
    }
}

#[test]
fn account_id_and_seed() {
    let (mut out, mut reason) = ([0u8; 24], [0u8; 96]);
    // SAFETY: NUL-terminated inputs and valid buffers.
    unsafe {
        let code = ripcord_account_id_normalise(
            c"0x112210F47DE98115".as_ptr(),
            out.as_mut_ptr(),
            out.len(),
            reason.as_mut_ptr(),
            reason.len(),
        );
        assert_eq!((code, text(&out)), (RIPCORD_ACCOUNT_ID_OK, "1234567890123456789".into()));
        let code = ripcord_account_id_normalise(
            c"FRGJ6fQQIhE=".as_ptr(),
            out.as_mut_ptr(),
            out.len(),
            reason.as_mut_ptr(),
            reason.len(),
        );
        assert_eq!(code, RIPCORD_ACCOUNT_ID_BASE64);
        assert!(text(&reason).contains("base64"));

        let (mut d1, mut d2) = ([0u8; 16], [0u8; 16]);
        let random = RipcordRandom { user: std::ptr::null_mut(), fill: Some(fill) };
        assert_eq!(
            ripcord_account_key_material(&random, d1.as_mut_ptr(), d2.as_mut_ptr()),
            RipcordStatus::Ok
        );
        let refusing = RipcordRandom { user: std::ptr::null_mut(), fill: Some(refuse) };
        assert_eq!(
            ripcord_account_key_material(&refusing, d1.as_mut_ptr(), d2.as_mut_ptr()),
            RipcordStatus::Rejected
        );
        assert_eq!(
            ripcord_account_key_material(&random, d1.as_mut_ptr(), d2.as_mut_ptr()),
            RipcordStatus::Ok
        );

        // The console's side seals a seed; the ABI recovers it from the published double base64.
        use ripcord_proto::halyard::account_seed;
        let seed = [0x42u8; 16];
        let sealed = account_seed::seal(true, &d1, &d2, &seed).expect("PS5 tables");
        let published = account_seed::encode_custom_data1(&sealed);
        let mut got = [0u8; 16];
        assert_eq!(
            ripcord_account_seed_recover(
                true,
                d1.as_ptr(),
                d2.as_ptr(),
                published.as_ptr(),
                published.len(),
                got.as_mut_ptr()
            ),
            RipcordStatus::Ok
        );
        assert_eq!(got, seed);
        assert_eq!(
            ripcord_account_seed_recover(true, d1.as_ptr(), d2.as_ptr(), b"!!".as_ptr(), 2, got.as_mut_ptr()),
            RipcordStatus::Rejected
        );
    }
}

#[test]
fn pin_registration_through_the_abi() {
    let (mut control, mut senkusha, mut stream) = (0u16, 0u16, 0u16);
    let random = RipcordRandom { user: std::ptr::null_mut(), fill: Some(fill) };
    // SAFETY: valid pointers throughout.
    unsafe {
        let console =
            ripcord_loopback_console_start(std::ptr::null(), &mut control, &mut senkusha, &mut stream);
        assert!(!console.is_null());
        let mut result: RipcordRegistResult = std::mem::zeroed();
        let host = [127u8, 0, 0, 1];
        let status = ripcord_regist_pin(
            host.as_ptr(),
            true,
            c"1234567890123456789".as_ptr(),
            12_345_678, // the scripted console's default PIN
            c"127.0.0.1".as_ptr(),
            control,
            true,
            false,
            &random,
            &mut result,
        );
        assert_eq!(status, RipcordStatus::Ok);
        assert_eq!(result.status, RIPCORD_REGIST_OK);
        assert!(result.saw_arm_reply);
        assert_eq!(&result.record.registration_key[..result.record.registration_key_length], &[0xab; 8]);
        assert!(result.record.is_ps5);

        let refusing = RipcordRandom { user: std::ptr::null_mut(), fill: Some(refuse) };
        ripcord_regist_pin(
            host.as_ptr(),
            true,
            c"1".as_ptr(),
            1,
            c"127.0.0.1".as_ptr(),
            control,
            true,
            false,
            &refusing,
            &mut result,
        );
        assert_eq!(result.status, RIPCORD_REGIST_NO_RANDOM, "a refused draw never becomes key material");
        ripcord_loopback_console_stop(console);
    }
}

/// A PIN registration against the loopback registration console, as a host makes one.
///
/// # Safety
/// `random` valid.
unsafe fn register(
    port: u16,
    is_ps5: bool,
    passcode: u32,
    v2: bool,
    random: &RipcordRandom,
) -> RipcordRegistResult {
    let host = [127u8, 0, 0, 1];
    // SAFETY: valid pointers throughout; zeroes are a valid RipcordRegistResult.
    unsafe {
        let mut result: RipcordRegistResult = std::mem::zeroed();
        let status = ripcord_regist_pin(
            host.as_ptr(),
            is_ps5,
            c"1234567890123456789".as_ptr(),
            passcode,
            c"127.0.0.1".as_ptr(),
            port,
            true,
            v2,
            random,
            &mut result,
        );
        assert_eq!(status, RipcordStatus::Ok);
        result
    }
}

/// # Safety
/// `console` live.
unsafe fn regist_report(console: *const RipcordLoopbackRegistConsole) -> RipcordRegistConsoleReport {
    let mut report = RipcordRegistConsoleReport::default();
    // SAFETY: forwarded; a valid out pointer.
    assert_eq!(unsafe { ripcord_loopback_regist_console_report(console, &mut report) }, RipcordStatus::Ok);
    report
}

/// The v2 flag reaches the wire, and RP-SupportGcm comes back in the record: a PS5 asked for v2 sends an
/// RP-Hmac the console verifies and is answered as a v2 pairing; asked for v1, it sends none.
#[test]
fn pin_registration_as_v2_through_the_abi() {
    let random = RipcordRandom { user: std::ptr::null_mut(), fill: Some(fill) };
    // Without the constants there is no key to send RP-Hmac under, and the pairing is a v1 one.
    let bundled = ripcord_interop_constants_bundled();
    let mut port = 0u16;
    // SAFETY: valid pointers throughout; the console is stopped once, last.
    unsafe {
        let console = ripcord_loopback_regist_console_start(true, true, false, &mut port);
        assert!(!console.is_null());

        let v2 = register(port, true, RIPCORD_LOOPBACK_REGIST_PIN, true, &random);
        assert_eq!(v2.status, RIPCORD_REGIST_OK);
        assert_eq!(v2.record.supports_gcm, bundled);
        assert_eq!(regist_report(console).hmac, if bundled { 1 } else { 0 });

        let v1 = register(port, true, RIPCORD_LOOPBACK_REGIST_PIN, false, &random);
        assert_eq!(v1.status, RIPCORD_REGIST_OK);
        assert!(!v1.record.supports_gcm);
        let report = regist_report(console);
        assert_eq!(report.hmac, 0, "a v1 request carries no RP-Hmac");
        assert_eq!(report.regist_requests, 2);
        assert!(report.arm_probes >= 2);

        // A wrong PIN decrypts to noise, which is not a record.
        let wrong = register(port, true, 11_111_111, false, &random);
        assert_eq!(wrong.status, RIPCORD_REGIST_BAD_RECORD);
        ripcord_loopback_regist_console_stop(console);
    }
}

#[test]
fn a_refused_pin_registration_says_why() {
    let random = RipcordRandom { user: std::ptr::null_mut(), fill: Some(fill) };
    let mut port = 0u16;
    // SAFETY: valid pointers throughout; the console is stopped once, last.
    unsafe {
        let console = ripcord_loopback_regist_console_start(true, false, true, &mut port);
        let refused = register(port, true, RIPCORD_LOOPBACK_REGIST_PIN, false, &random);
        assert_eq!(refused.status, RIPCORD_REGIST_REFUSED);
        assert_eq!(refused.http_status, 403);
        assert_eq!(text(&refused.console_reason), "80108b10");
        ripcord_loopback_regist_console_stop(console);
    }
}

#[test]
fn pin_registration_with_a_ps4() {
    let random = RipcordRandom { user: std::ptr::null_mut(), fill: Some(fill) };
    let mut port = 0u16;
    // SAFETY: valid pointers throughout; the console is stopped once, last.
    unsafe {
        let console = ripcord_loopback_regist_console_start(false, false, false, &mut port);
        // v2 is a PS5's only: asked for it, a PS4 pairs as v1 and sends no RP-Hmac.
        let r = register(port, false, RIPCORD_LOOPBACK_REGIST_PIN, true, &random);
        assert_eq!(r.status, RIPCORD_REGIST_OK);
        assert!(!r.record.is_ps5);
        assert!(!r.record.supports_gcm);
        assert_eq!(regist_report(console).hmac, 0);
        ripcord_loopback_regist_console_stop(console);
    }
}

/// The loopback discovery console, driven the way a host drives the engine's discovery: the engine builds
/// the probe and the wake and parses the reply, and the host owns the socket.
#[test]
fn the_loopback_discovery_console_answers_and_wakes() {
    use std::net::UdpSocket;
    use std::time::Duration;

    let mut port = 0u16;
    // SAFETY: a valid out pointer.
    let console = unsafe { ripcord_loopback_discovery_console_start(true, false, true, &mut port) };
    assert!(!console.is_null());
    let socket = UdpSocket::bind("127.0.0.1:0").unwrap();
    socket.set_read_timeout(Some(Duration::from_secs(2))).unwrap();
    let (mut buf, mut n, mut vendor_port, mut source) = ([0u8; 512], 0usize, 0u16, 0u16);
    let search = |buf: &mut [u8; 512], n: &mut usize| -> RipcordDiscoveredConsole {
        let mut probe_port = 0u16;
        // SAFETY: valid buffers.
        unsafe {
            assert_eq!(
                ripcord_discovery_probe(true, buf.as_mut_ptr(), buf.len(), n, &mut probe_port),
                RipcordStatus::Ok
            );
            socket.send_to(&buf[..*n], ("127.0.0.1", port)).unwrap();
            let (got, _) = socket.recv_from(buf).unwrap();
            let mut c: RipcordDiscoveredConsole = std::mem::zeroed();
            assert_eq!(ripcord_discovery_parse(buf.as_ptr(), got, &mut c), RipcordStatus::Ok);
            c
        }
    };
    let resting = search(&mut buf, &mut n);
    assert_eq!(text(&resting.host_id), "SCRIPTED-PS5");
    assert!(!resting.is_awake);

    let key = b"1a2b3c4d";
    // SAFETY: valid buffers.
    unsafe {
        assert_eq!(
            ripcord_wake_payload(
                true,
                key.as_ptr(),
                key.len(),
                buf.as_mut_ptr(),
                buf.len(),
                &mut n,
                &mut vendor_port,
                &mut source
            ),
            RipcordStatus::Ok
        );
    }
    socket.send_to(&buf[..n], ("127.0.0.1", port)).unwrap();
    let wake = buf[..n].to_vec();
    let deadline = std::time::Instant::now() + Duration::from_secs(2);
    // SAFETY: a zeroed report is a valid bit pattern; the console is live.
    let mut report: RipcordDiscoveryConsoleReport = unsafe { std::mem::zeroed() };
    while report.wakes == 0 && std::time::Instant::now() < deadline {
        // SAFETY: as above.
        assert_eq!(
            unsafe { ripcord_loopback_discovery_console_report(console, &mut report) },
            RipcordStatus::Ok
        );
    }
    assert_eq!((report.probes, report.wakes), (1, 1));
    assert_eq!(&report.last_wake[..report.last_wake_length], wake.as_slice());
    assert!(search(&mut buf, &mut n).is_awake, "a wake wakes it");
    // SAFETY: freed once.
    unsafe { ripcord_loopback_discovery_console_stop(console) };
}
