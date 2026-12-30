//! Short-lived read-only connections to the clients' SQLite databases.
use std::{
    ffi::{c_char, c_int, c_void, CString},
    path::Path,
    ptr::{null, null_mut},
};

type Handle = *mut c_void;

#[link(name = "winsqlite3")]
extern "C" {
    fn sqlite3_open_v2(
        path: *const c_char,
        out: *mut Handle,
        flags: c_int,
        vfs: *const c_char,
    ) -> c_int;
    fn sqlite3_close(db: Handle) -> c_int;
    fn sqlite3_busy_timeout(db: Handle, ms: c_int) -> c_int;
    fn sqlite3_prepare_v2(
        db: Handle,
        sql: *const c_char,
        n: c_int,
        out: *mut Handle,
        tail: *mut *const c_char,
    ) -> c_int;
    fn sqlite3_stmt_readonly(stmt: Handle) -> c_int;
    fn sqlite3_step(stmt: Handle) -> c_int;
    fn sqlite3_finalize(stmt: Handle) -> c_int;
    fn sqlite3_column_text(stmt: Handle, col: c_int) -> *const u8;
    fn sqlite3_column_bytes(stmt: Handle, col: c_int) -> c_int;
    fn sqlite3_column_int64(stmt: Handle, col: c_int) -> i64;
}

pub(super) struct Db(Handle);
pub(super) struct Row(Handle);

impl Drop for Db {
    fn drop(&mut self) {
        unsafe {
            sqlite3_close(self.0);
        }
    }
}
impl Drop for Row {
    fn drop(&mut self) {
        unsafe {
            sqlite3_finalize(self.0);
        }
    }
}

impl Db {
    pub(super) fn open(path: &Path) -> Option<Self> {
        if !path.is_file() {
            return None;
        }
        Self::connect(path.to_str()?)
    }

    fn connect(path: &str) -> Option<Self> {
        const READ_ONLY_URI: i32 = 0x01 | 0x40;
        let mut db = null_mut();
        let name = CString::new(path).ok()?;
        unsafe {
            let rc = sqlite3_open_v2(name.as_ptr(), &mut db, READ_ONLY_URI, null());
            if db.is_null() {
                return None;
            }
            let db = Self(db);
            if rc != 0 {
                return None;
            }
            sqlite3_busy_timeout(db.0, 250);
            Some(db)
        }
    }

    pub(super) fn attach_history(&self, path: &Path) -> Option<()> {
        if !path.is_file() {
            return None;
        }
        // Escape URI separators as well as SQL quotes. The attached database must also be read-only.
        let uri = path
            .to_str()?
            .replace('\\', "/")
            .replace('%', "%25")
            .replace('#', "%23")
            .replace('?', "%3F")
            .replace('\'', "''");
        self.query(
            &format!("ATTACH DATABASE 'file:{uri}?mode=ro' AS history"),
            |_| Some(()),
        )?;
        Some(())
    }

    pub(super) fn query<T>(
        &self,
        sql: &str,
        mut read: impl FnMut(&Row) -> Option<T>,
    ) -> Option<Vec<T>> {
        let sql = CString::new(sql).ok()?;
        let mut stmt = null_mut();
        unsafe {
            if sqlite3_prepare_v2(self.0, sql.as_ptr(), -1, &mut stmt, null_mut()) != 0
                || stmt.is_null()
            {
                return None;
            }
            let row = Row(stmt);
            if sqlite3_stmt_readonly(row.0) == 0 {
                return None;
            }
            let mut rows = Vec::new();
            loop {
                match sqlite3_step(row.0) {
                    100 => {
                        if let Some(item) = read(&row) {
                            rows.push(item)
                        }
                    }
                    101 => return Some(rows),
                    _ => return None,
                }
            }
        }
    }
}
impl Row {
    pub(super) fn text(&self, col: i32) -> String {
        unsafe {
            let data = sqlite3_column_text(self.0, col);
            if data.is_null() {
                return String::new();
            }
            let len = sqlite3_column_bytes(self.0, col);
            if !(1..=2_097_152).contains(&len) {
                return String::new();
            }
            String::from_utf8_lossy(std::slice::from_raw_parts(data, len as usize)).into_owned()
        }
    }
    pub(super) fn number(&self, col: i32) -> i64 {
        unsafe { sqlite3_column_int64(self.0, col) }
    }
}

#[cfg(test)]
pub(super) fn fixture(statements: &[&str]) -> Db {
    // Synthetic fixtures can only be built in memory. Production connections remain read-only.
    unsafe {
        let mut handle = null_mut();
        assert_eq!(
            sqlite3_open_v2(c":memory:".as_ptr(), &mut handle, 0x06, null()),
            0
        );
        let db = Db(handle);
        for sql in statements {
            let text = CString::new(*sql).unwrap();
            let mut stmt = null_mut();
            assert_eq!(
                sqlite3_prepare_v2(db.0, text.as_ptr(), -1, &mut stmt, null_mut()),
                0
            );
            let row = Row(stmt);
            assert_eq!(sqlite3_step(row.0), 101);
        }
        db
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn reads_utf8_and_rejects_writes() {
        let db = Db::connect(":memory:").unwrap();
        assert_eq!(
            db.query("SELECT '示例',42", |r| Some((r.text(0), r.number(1)))),
            Some(vec![("示例".into(), 42)])
        );
        assert!(db
            .query("CREATE TABLE forbidden(id)", |_| Some(()))
            .is_none());
        assert!(db
            .query("ATTACH DATABASE ':memory:' AS history", |_| Some(()))
            .is_some());
    }
}
