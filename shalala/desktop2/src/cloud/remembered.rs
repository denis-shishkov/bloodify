use std::{
    env, fs,
    fs::OpenOptions,
    io::{self, Read, Write},
    path::PathBuf,
    sync::atomic::{AtomicU64, Ordering},
};

use super::{ORIGIN, SESSION_EXPIRED, valid_cookie};

const MAX_SESSION_FILE: u64 = 4096;
static TEMP_ID: AtomicU64 = AtomicU64::new(0);

fn path() -> Result<PathBuf, String> {
    env::var_os("LOCALAPPDATA")
        .map(|dir| PathBuf::from(dir).join("Shalala2").join("session.bin"))
        .ok_or_else(|| "Локальная папка профиля недоступна.".into())
}

fn purpose() -> String {
    format!("Shalala Desktop 2 session {ORIGIN}")
}

pub(super) fn exists() -> bool {
    path().is_ok_and(|path| path.is_file())
}

pub(super) fn forget() -> Result<(), String> {
    if !cfg!(windows) {
        return Ok(());
    }
    let Ok(path) = path() else {
        return Ok(());
    };
    match fs::remove_file(path) {
        Ok(()) => Ok(()),
        Err(error) if error.kind() == io::ErrorKind::NotFound => Ok(()),
        Err(error) => Err(format!("Не удалось удалить сохранённый сеанс. {error}")),
    }
}

pub(super) fn load() -> Result<String, String> {
    let path = path()?;
    let file = fs::File::open(path).map_err(|error| {
        if error.kind() == io::ErrorKind::NotFound {
            SESSION_EXPIRED.into()
        } else {
            format!("Не удалось прочитать сохранённый сеанс. {error}")
        }
    })?;
    let mut buffer = Vec::new();
    file.take(MAX_SESSION_FILE + 1)
        .read_to_end(&mut buffer)
        .map_err(|error| error.to_string())?;
    if buffer.len() as u64 <= MAX_SESSION_FILE {
        if let Ok(login) = unprotect(&buffer, purpose().as_bytes())
            .and_then(|bytes| String::from_utf8(bytes).map_err(|_| SESSION_EXPIRED.to_string()))
        {
            if valid_cookie(&login) {
                return Ok(login);
            }
        }
    }
    forget()?;
    Err(SESSION_EXPIRED.into())
}

pub(super) fn save(login: &str) -> Result<(), String> {
    if !valid_cookie(login) {
        return Err(SESSION_EXPIRED.into());
    }
    let encrypted = protect(login.as_bytes(), purpose().as_bytes())?;
    let path = path()?;
    let directory = path.parent().ok_or("Локальная папка профиля недоступна.")?;
    fs::create_dir_all(directory).map_err(|error| error.to_string())?;
    let (temporary, mut file) = loop {
        let serial = TEMP_ID.fetch_add(1, Ordering::Relaxed);
        let temporary = directory.join(format!(".session-{}-{serial}.tmp", std::process::id()));
        match OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&temporary)
        {
            Ok(file) => break (temporary, file),
            Err(error) if error.kind() == io::ErrorKind::AlreadyExists => {}
            Err(error) => return Err(format!("Не удалось сохранить сеанс. {error}")),
        }
    };
    let written = file.write_all(&encrypted).and_then(|()| file.sync_all());
    drop(file);
    let result = written.and_then(|()| fs::rename(&temporary, &path));
    if result.is_err() {
        let _ = fs::remove_file(temporary);
    }
    result.map_err(|error| format!("Не удалось сохранить сеанс. {error}"))
}

#[cfg(windows)]
pub fn protect(data: &[u8], entropy: &[u8]) -> Result<Vec<u8>, String> {
    windows::transform(data, entropy, true)
}

#[cfg(windows)]
pub fn unprotect(data: &[u8], entropy: &[u8]) -> Result<Vec<u8>, String> {
    windows::transform(data, entropy, false)
}

#[cfg(not(windows))]
pub fn protect(_: &[u8], _: &[u8]) -> Result<Vec<u8>, String> {
    Err("Для защиты сеанса требуется Windows.".into())
}

#[cfg(not(windows))]
pub fn unprotect(_: &[u8], _: &[u8]) -> Result<Vec<u8>, String> {
    Err("Для чтения защищённого сеанса требуется Windows.".into())
}

#[cfg(windows)]
mod windows {
    use std::{ffi::c_void, io, ptr, slice};

    #[repr(C)]
    struct Blob {
        len: u32,
        data: *mut u8,
    }

    impl Blob {
        fn input(data: &[u8]) -> Result<Self, String> {
            Ok(Self {
                len: u32::try_from(data.len()).map_err(|_| "Данные слишком велики.")?,
                data: data.as_ptr().cast_mut(),
            })
        }
    }

    #[link(name = "crypt32")]
    unsafe extern "system" {
        fn CryptProtectData(
            input: *const Blob,
            description: *const u16,
            entropy: *const Blob,
            reserved: *mut c_void,
            prompt: *mut c_void,
            flags: u32,
            output: *mut Blob,
        ) -> i32;

        fn CryptUnprotectData(
            input: *const Blob,
            description: *mut *mut u16,
            entropy: *const Blob,
            reserved: *mut c_void,
            prompt: *mut c_void,
            flags: u32,
            output: *mut Blob,
        ) -> i32;
    }

    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn LocalFree(handle: *mut c_void) -> *mut c_void;
    }

    pub(super) fn transform(data: &[u8], entropy: &[u8], encrypt: bool) -> Result<Vec<u8>, String> {
        const CRYPTPROTECT_UI_FORBIDDEN: u32 = 1;
        let input = Blob::input(data)?;
        let extra = Blob::input(entropy)?;
        let entropy = if entropy.is_empty() {
            ptr::null()
        } else {
            &extra
        };
        let mut output = Blob {
            len: 0,
            data: ptr::null_mut(),
        };
        // DPAPI reads both input blobs during the call and allocates its output with LocalAlloc.
        let success = unsafe {
            if encrypt {
                CryptProtectData(
                    &input,
                    ptr::null(),
                    entropy,
                    ptr::null_mut(),
                    ptr::null_mut(),
                    CRYPTPROTECT_UI_FORBIDDEN,
                    &mut output,
                )
            } else {
                CryptUnprotectData(
                    &input,
                    ptr::null_mut(),
                    entropy,
                    ptr::null_mut(),
                    ptr::null_mut(),
                    CRYPTPROTECT_UI_FORBIDDEN,
                    &mut output,
                )
            }
        };
        if success == 0 {
            return Err(io::Error::last_os_error().to_string());
        }
        if output.data.is_null() {
            return Ok(Vec::new());
        }
        // DPAPI provides a non-null allocation holding exactly len bytes on successful return.
        let bytes = unsafe {
            let bytes = slice::from_raw_parts(output.data, output.len as usize).to_vec();
            if !encrypt {
                for index in 0..output.len as usize {
                    output.data.add(index).write_volatile(0);
                }
            }
            LocalFree(output.data.cast());
            bytes
        };
        Ok(bytes)
    }
}

#[cfg(all(test, windows))]
mod tests {
    use super::{protect, unprotect};

    #[test]
    fn dpapi_ciphertext_requires_matching_purpose() {
        let plaintext = b"session test only";
        let encrypted = protect(plaintext, b"Shalala 2 test purpose").unwrap();
        assert_ne!(encrypted, plaintext);
        assert!(unprotect(&encrypted, b"another purpose").is_err());
        assert_eq!(
            unprotect(&encrypted, b"Shalala 2 test purpose").unwrap(),
            plaintext
        );
    }
}
