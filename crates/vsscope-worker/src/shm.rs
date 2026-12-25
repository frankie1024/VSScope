use std::io;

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
            #[cfg(all(
                target_os = "linux",
                any(target_arch = "aarch64", target_arch = "arm")
            ))]
            const O_NOFOLLOW: i32 = 0x10000;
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
