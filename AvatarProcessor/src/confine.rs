//! What the process gives up before it reads the upload, so that an upload that gets the better of a
//! decoder finds little to work with. Linux only, which is what the API is deployed on: elsewhere this
//! does nothing.
//!
//! - No more memory than the largest image allowed needs, with room to spare. Without this a run that
//!   allocates without end takes the API down with it, as both count against the same container.
//! - No more processor time than the slowest upload allowed needs, several times over. The API stops a
//!   run that takes too long itself, this is for when the API is no longer there to do it.
//! - No new file descriptors. The upload and the avatar go through the ones the process was started with,
//!   and nothing else is needed: no file can be opened, so not the API's configuration or the environment
//!   of the process that started this one, and no socket either.
//! - No new processes, and no new privileges through running another program.
//!
//! This is not a sandbox. The process still runs as the same user as the API, and what the kernel lets
//! one process of a user do to another without opening a file, it can still do.

#[cfg(target_os = "linux")]
pub fn confine() -> Result<(), String> {
    linux::confine()
}

#[cfg(not(target_os = "linux"))]
pub fn confine() -> Result<(), String> {
    Ok(())
}

#[cfg(target_os = "linux")]
mod linux {
    use std::io;

    /// The pixels of an image are at most 256 MiB decoded and as much again cropped, and the rest is small
    /// next to that.
    const MAX_ADDRESS_SPACE_BYTES: u64 = 1024 * 1024 * 1024;

    /// The slowest upload allowed takes a few seconds.
    const MAX_CPU_SECONDS: u64 = 60;

    // glibc has a type of its own for the resource, everything else takes an int.
    #[cfg(target_env = "gnu")]
    type Resource = libc::__rlimit_resource_t;
    #[cfg(not(target_env = "gnu"))]
    type Resource = libc::c_int;

    pub fn confine() -> Result<(), String> {
        lower(libc::RLIMIT_AS, MAX_ADDRESS_SPACE_BYTES, "memory")?;
        lower(libc::RLIMIT_CPU, MAX_CPU_SECONDS, "processor time")?;
        lower(libc::RLIMIT_NPROC, 0, "processes")?;
        // Last, as nothing can be opened from here on. Stdin, stdout and stderr stay as they are.
        lower(libc::RLIMIT_NOFILE, 0, "open files")?;

        // SAFETY: takes no pointers, and only changes what this process may do from here on.
        if unsafe { libc::prctl(libc::PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0) } != 0 {
            return Err(format!("giving up new privileges failed: {}", io::Error::last_os_error()));
        }

        Ok(())
    }

    /// Lowers a limit of this process to `wanted`, or leaves it where it is if that is lower still. A
    /// limit that was lowered cannot be raised again.
    fn lower(resource: Resource, wanted: u64, what: &str) -> Result<(), String> {
        let mut limit = libc::rlimit { rlim_cur: 0, rlim_max: 0 };
        // SAFETY: `limit` is a valid rlimit for the kernel to fill.
        if unsafe { libc::getrlimit(resource, &mut limit) } != 0 {
            return Err(format!("reading the limit on {what} failed: {}", io::Error::last_os_error()));
        }

        let value = libc::rlim_t::try_from(wanted).unwrap_or(libc::rlim_t::MAX).min(limit.rlim_max);
        let limit = libc::rlimit { rlim_cur: value, rlim_max: value };
        // SAFETY: `limit` is a valid rlimit, and the kernel only reads it.
        if unsafe { libc::setrlimit(resource, &limit) } != 0 {
            return Err(format!("lowering the limit on {what} failed: {}", io::Error::last_os_error()));
        }

        Ok(())
    }
}
