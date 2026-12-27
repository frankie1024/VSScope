use std::io;

#[cfg(any(windows, test))]
pub(crate) fn validate_windows_shm_open(name: &str, capacity: usize) -> io::Result<()> {
    if capacity == 0 {
        return Err(io::Error::new(
            io::ErrorKind::InvalidInput,
            "Shared memory capacity must be greater than zero",
        ));
    }
    if name.contains('\0') {
        return Err(io::Error::new(
            io::ErrorKind::InvalidInput,
            "Shared memory name must not contain NUL bytes",
        ));
    }
    const PREFIX: &str = "Local\\VSScope.Frame.";
    let Some(suffix) = name.strip_prefix(PREFIX) else {
        return Err(io::Error::new(
            io::ErrorKind::PermissionDenied,
            "Refusing to open shared memory outside expected VSScope namespace",
        ));
    };
    if suffix.is_empty()
        || !suffix
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b == b'-' || b == b'_')
    {
        return Err(io::Error::new(
            io::ErrorKind::InvalidInput,
            "Shared memory name suffix must be non-empty ASCII alphanumeric, hyphen, or underscore",
        ));
    }
    Ok(())
}

#[cfg(windows)]
mod platform {
    use std::ffi::c_void;
    use std::io;

    const FILE_MAP_WRITE: u32 = 0x0002;

    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn OpenFileMappingW(dw_desired_access: u32, b_inherit_handle: i32, lp_name: *const u16) -> *mut c_void;
        fn MapViewOfFile(h_file_mapping: *mut c_void, dw_desired_access: u32, hi: u32, lo: u32, bytes: usize) -> *mut c_void;
        fn UnmapViewOfFile(lp_base_address: *const c_void) -> i32;
        fn CloseHandle(h_object: *mut c_void) -> i32;
    }

    pub struct SharedMemoryView {
        name: String,
        handle: *mut c_void,
        ptr: *mut u8,
        capacity: usize,
    }

    impl SharedMemoryView {
        pub fn open(name: &str, capacity: usize) -> io::Result<Self> {
            super::validate_windows_shm_open(name, capacity)?;
            let wide: Vec<u16> = name.encode_utf16().chain(std::iter::once(0)).collect();
            let handle = unsafe { OpenFileMappingW(FILE_MAP_WRITE, 0, wide.as_ptr()) };
            if handle.is_null() {
                return Err(io::Error::last_os_error());
            }
            let ptr = unsafe { MapViewOfFile(handle, FILE_MAP_WRITE, 0, 0, capacity) } as *mut u8;
            if ptr.is_null() {
                let err = io::Error::last_os_error();
                unsafe { CloseHandle(handle) };
                return Err(err);
            }
            Ok(Self {
                name: name.to_string(),
                handle,
                ptr,
                capacity,
            })
        }

        pub fn matches(&self, name: &str, capacity: usize) -> bool {
            self.name == name && self.capacity == capacity
        }

        pub fn write(&mut self, data: &[u8]) -> io::Result<usize> {
            if data.len() > self.capacity {
                return Err(io::Error::new(
                    io::ErrorKind::InvalidInput,
                    format!("frame ({} B) exceeds shared memory ({} B)", data.len(), self.capacity),
                ));
            }
            unsafe {
                std::ptr::copy_nonoverlapping(data.as_ptr(), self.ptr, data.len());
            }
            Ok(data.len())
        }
    }

    impl Drop for SharedMemoryView {
        fn drop(&mut self) {
            unsafe {
                if !self.ptr.is_null() {
                    UnmapViewOfFile(self.ptr as *const c_void);
                }
                if !self.handle.is_null() {
                    CloseHandle(self.handle);
                }
            }
        }
    }
}

#[cfg(not(windows))]
mod platform {
    use std::fs::OpenOptions;
    use std::io::{self, Seek, SeekFrom, Write};

    pub struct SharedMemoryView {
        name: String,
        file: std::fs::File,
        capacity: usize,
    }

    impl SharedMemoryView {
        pub fn open(name: &str, capacity: usize) -> io::Result<Self> {
            if capacity == 0 {
                return Err(io::Error::new(
                    io::ErrorKind::InvalidInput,
                    "Shared memory capacity must be greater than zero",
                ));
            }
            let path = std::path::Path::new(name);
            let file_name = path
                .file_name()
                .and_then(|s| s.to_str())
                .unwrap_or_default();
            let valid_dir = path.parent().is_some_and(|p| {
                p == std::path::Path::new("/dev/shm") || p == std::env::temp_dir()
            });
            if !valid_dir
                || !file_name.starts_with("vsscope-frame-")
                || !file_name.ends_with(".shm")
                || name.contains("..")
            {
                return Err(io::Error::new(
                    io::ErrorKind::PermissionDenied,
                    "Refusing to open shared memory outside expected VSScope shm location",
                ));
            }
            use std::os::unix::fs::OpenOptionsExt;
            #[cfg(any(
                target_os = "macos",
                target_os = "ios",
                target_os = "freebsd",
                target_os = "openbsd",
                target_os = "netbsd"
            ))]
            const O_NOFOLLOW: i32 = 0x0100;
            // Linux UAPI: arch/arm and arch/arm64 define O_NOFOLLOW as octal 0100000 (0x8000),
            // whereas asm-generic/fcntl.h (x86_64, riscv, etc.) defines it as octal 0400000 (0x20000).
            // (0x10000 / octal 0200000 is O_DIRECT on arm/arm64.)
            #[cfg(all(
                target_os = "linux",
                any(target_arch = "aarch64", target_arch = "arm")
            ))]
            const O_NOFOLLOW: i32 = 0x8000;
            #[cfg(not(any(
                target_os = "macos",
                target_os = "ios",
                target_os = "freebsd",
                target_os = "openbsd",
                target_os = "netbsd",
                all(target_os = "linux", any(target_arch = "aarch64", target_arch = "arm"))
            )))]
            const O_NOFOLLOW: i32 = 0x20000;
            let file = OpenOptions::new()
                .read(true)
                .write(true)
                .custom_flags(O_NOFOLLOW)
                .open(path)?;
            Ok(Self {
                name: name.to_string(),
                file,
                capacity,
            })
        }

        pub fn matches(&self, name: &str, capacity: usize) -> bool {
            self.name == name && self.capacity == capacity
        }

        pub fn write(&mut self, data: &[u8]) -> io::Result<usize> {
            if data.len() > self.capacity {
                return Err(io::Error::new(io::ErrorKind::InvalidInput, "frame exceeds shared memory"));
            }
            self.file.seek(SeekFrom::Start(0))?;
            self.file.write_all(data)?;
            Ok(data.len())
        }
    }
}

pub struct ShmTransport {
    cached: Option<platform::SharedMemoryView>,
}

impl ShmTransport {
    pub fn new() -> Self {
        Self { cached: None }
    }

    pub fn write(&mut self, name: &str, capacity: usize, data: &[u8]) -> io::Result<usize> {
        let reuse = self
            .cached
            .as_ref()
            .is_some_and(|view| view.matches(name, capacity));
        if !reuse {
            self.cached = Some(platform::SharedMemoryView::open(name, capacity)?);
        }
        self.cached.as_mut().expect("opened view").write(data)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn windows_shm_validation_accepts_expected_names_and_rejects_invalid() {
        // Matches SharedFrameBuffer.cs format: Local\VSScope.Frame.<32-char GUID "N">
        assert!(validate_windows_shm_open("Local\\VSScope.Frame.0123456789abcdef0123456789abcdef", 4096).is_ok());
        assert!(validate_windows_shm_open("Local\\VSScope.Frame.test-slot_1", 1).is_ok());

        // Zero capacity rejected
        assert_eq!(
            validate_windows_shm_open("Local\\VSScope.Frame.abcd", 0).unwrap_err().kind(),
            io::ErrorKind::InvalidInput
        );
        // Interior NUL rejected
        assert_eq!(
            validate_windows_shm_open("Local\\VSScope.Frame.ab\0cd", 4096).unwrap_err().kind(),
            io::ErrorKind::InvalidInput
        );
        // Wrong prefix / Global namespace / traversal rejected
        assert_eq!(
            validate_windows_shm_open("Global\\VSScope.Frame.abcd", 4096).unwrap_err().kind(),
            io::ErrorKind::PermissionDenied
        );
        assert_eq!(
            validate_windows_shm_open("Local\\OtherApp.Frame.abcd", 4096).unwrap_err().kind(),
            io::ErrorKind::PermissionDenied
        );
        // Empty suffix or disallowed characters rejected
        assert_eq!(
            validate_windows_shm_open("Local\\VSScope.Frame.", 4096).unwrap_err().kind(),
            io::ErrorKind::InvalidInput
        );
        assert_eq!(
            validate_windows_shm_open("Local\\VSScope.Frame.a\\b", 4096).unwrap_err().kind(),
            io::ErrorKind::InvalidInput
        );
        assert_eq!(
            validate_windows_shm_open("Local\\VSScope.Frame.a..b", 4096).unwrap_err().kind(),
            io::ErrorKind::InvalidInput
        );
    }
}
