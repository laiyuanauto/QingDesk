use super::{config, current};
use std::cell::Cell;
use windows::{
    core::{implement, w, Ref, Result},
    Win32::{
        Foundation::{HGLOBAL, HWND, LPARAM, POINTL, WPARAM},
        System::{
            Com::{IDataObject, DVASPECT_CONTENT, FORMATETC, TYMED_HGLOBAL},
            DataExchange::RegisterClipboardFormatW,
            Memory::{GlobalLock, GlobalSize, GlobalUnlock},
            Ole::*,
            SystemServices::MODIFIERKEYS_FLAGS,
        },
        UI::{
            Shell::{DragQueryFileW, HDROP},
            WindowsAndMessaging::{PostMessageW, WM_APP},
        },
    },
};

pub const DROPPED: u32 = WM_APP + 0x83;
pub struct Registration(HWND);
impl Registration {
    pub fn register(hwnd: HWND) -> Option<Self> {
        unsafe {
            OleInitialize(None).ok()?;
            let target: IDropTarget = Target {
                hwnd: hwnd.0 as usize,
                kind: Cell::new(None),
                url_format: RegisterClipboardFormatW(w!("UniformResourceLocatorW")) as u16,
            }
            .into();
            if RegisterDragDrop(hwnd, &target).is_err() {
                drop(target);
                OleUninitialize();
                return None;
            }
            Some(Self(hwnd))
        }
    }
}
impl Drop for Registration {
    fn drop(&mut self) {
        unsafe {
            let _ = RevokeDragDrop(self.0);
            OleUninitialize()
        }
    }
}
pub struct Payload {
    pub count: u32,
    pub items: Vec<String>,
}
impl Payload {
    pub fn files(drop: HDROP) -> Self {
        let count = unsafe { DragQueryFileW(drop, u32::MAX, None) };
        let mut buffer = vec![0u16; 32768];
        let mut items = Vec::new();
        for i in 0..count.min(8) {
            let n = unsafe { DragQueryFileW(drop, i, Some(&mut buffer)) } as usize;
            if n > 0 && n < buffer.len() - 1 {
                if let Ok(path) = String::from_utf16(&buffer[..n]) {
                    items.push(path)
                }
            }
        }
        Self { count, items }
    }
    fn url(words: &[u16]) -> Option<Self> {
        let end = words.iter().position(|&c| c == 0)?;
        let raw = String::from_utf16(&words[..end]).ok()?;
        let url = raw.trim();
        config::website(url).then(|| Self {
            count: 1,
            items: vec![url.to_string()],
        })
    }
    unsafe fn text(block: HGLOBAL) -> Option<Self> {
        let bytes = GlobalSize(block);
        if !(2..=128 * 1024).contains(&bytes) {
            return None;
        }
        let ptr = GlobalLock(block).cast::<u16>();
        if ptr.is_null() {
            return None;
        }
        let result = Self::url(std::slice::from_raw_parts(ptr, bytes / 2));
        let _ = GlobalUnlock(block);
        result
    }
}
fn format(id: u16) -> FORMATETC {
    FORMATETC {
        cfFormat: id,
        dwAspect: DVASPECT_CONTENT.0,
        lindex: -1,
        tymed: TYMED_HGLOBAL.0 as u32,
        ..Default::default()
    }
}

#[implement(IDropTarget)]
struct Target {
    hwnd: usize,
    kind: Cell<Option<u16>>,
    url_format: u16,
}
fn effect(allowed: DROPEFFECT, supported: bool) -> DROPEFFECT {
    if supported && allowed.0 & DROPEFFECT_COPY.0 != 0 {
        DROPEFFECT_COPY
    } else if supported && allowed.0 & DROPEFFECT_LINK.0 != 0 {
        DROPEFFECT_LINK
    } else {
        DROPEFFECT_NONE
    }
}
impl Target_Impl {
    fn read(&self, object: &IDataObject) -> Option<Payload> {
        let kind = self.kind.get()?;
        unsafe {
            let mut medium = object.GetData(&format(kind)).ok()?;
            let result = if medium.tymed != TYMED_HGLOBAL.0 as u32 || medium.u.hGlobal.is_invalid()
            {
                None
            } else if kind == CF_HDROP.0 {
                Some(Payload::files(HDROP(medium.u.hGlobal.0)))
            } else {
                Payload::text(medium.u.hGlobal)
            };
            // OLE owns the HDROP and the UTF-16 block. Neither should be DragFinish'ed.
            ReleaseStgMedium(&mut medium);
            result.filter(|payload| !payload.items.is_empty())
        }
    }
}
impl IDropTarget_Impl for Target_Impl {
    fn DragEnter(
        &self,
        data: Ref<IDataObject>,
        _: MODIFIERKEYS_FLAGS,
        _: &POINTL,
        out: *mut DROPEFFECT,
    ) -> Result<()> {
        let format = data.as_ref().and_then(|obj| {
            [CF_HDROP.0, self.url_format, CF_UNICODETEXT.0]
                .into_iter()
                .find(|&id| id != 0 && unsafe { obj.QueryGetData(&format(id)).is_ok() })
        });
        self.kind.set(format);
        if let Some(value) = unsafe { out.as_mut() } {
            *value = effect(*value, format.is_some());
        }
        Ok(())
    }
    fn DragOver(&self, _: MODIFIERKEYS_FLAGS, _: &POINTL, out: *mut DROPEFFECT) -> Result<()> {
        if let Some(value) = unsafe { out.as_mut() } {
            *value = effect(*value, self.kind.get().is_some());
        }
        Ok(())
    }
    fn DragLeave(&self) -> Result<()> {
        self.kind.set(None);
        Ok(())
    }
    fn Drop(
        &self,
        data: Ref<IDataObject>,
        _: MODIFIERKEYS_FLAGS,
        pt: &POINTL,
        out: *mut DROPEFFECT,
    ) -> Result<()> {
        let Some(value) = (unsafe { out.as_mut() }) else {
            return Ok(());
        };
        let allowed = effect(*value, self.kind.get().is_some());
        *value = DROPEFFECT_NONE;
        if allowed == DROPEFFECT_NONE {
            return Ok(());
        }
        let payload = data.as_ref().and_then(|source| self.read(source));
        self.kind.set(None);
        if let Some(payload) = payload {
            // Complete the OLE transaction before showing any replacement confirmation.
            let accepted = current()
                .and_then(|state| {
                    state.with(|ui| {
                        let panel = &mut ui.ring;
                        if panel.hwnd.0 as usize != self.hwnd
                            || !panel.visible
                            || panel.pending.is_some()
                        {
                            return false;
                        }
                        if unsafe { PostMessageW(Some(panel.hwnd), DROPPED, WPARAM(0), LPARAM(0)) }
                            .is_err()
                        {
                            return false;
                        }
                        panel.pending = Some((*pt, payload));
                        true
                    })
                })
                .unwrap_or(false);
            if accepted {
                *value = allowed
            }
        }
        Ok(())
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn native_registration_and_text_buffer_without_showing_a_window() {
        use windows::Win32::{
            Foundation::GlobalFree,
            System::Memory::{GlobalAlloc, GMEM_MOVEABLE},
            UI::WindowsAndMessaging::*,
        };
        unsafe {
            let hwnd = CreateWindowExW(
                WS_EX_TOOLWINDOW,
                w!("STATIC"),
                w!("test"),
                WS_POPUP,
                0,
                0,
                1,
                1,
                None,
                None,
                None,
                None,
            )
            .unwrap();
            let registration = Registration::register(hwnd);
            let url = "https://example.org/工程";
            let text: Vec<_> = url.encode_utf16().chain([0]).collect();
            let data = GlobalAlloc(GMEM_MOVEABLE, std::mem::size_of_val(text.as_slice())).unwrap();
            let dst = GlobalLock(data).cast::<u16>();
            assert!(!dst.is_null());
            std::ptr::copy_nonoverlapping(text.as_ptr(), dst, text.len());
            let _ = GlobalUnlock(data);
            let result = Payload::text(data);
            let _ = GlobalFree(Some(data));
            let registered = registration.is_some();
            drop(registration);
            let hidden = !IsWindowVisible(hwnd).as_bool();
            let _ = DestroyWindow(hwnd);
            assert!(registered && hidden);
            assert_eq!(result.unwrap().items, [url]);
        }
    }
    #[test]
    fn text_drops_accept_only_web_addresses_and_never_request_move() {
        let drop_url = |s: &str| Payload::url(&s.encode_utf16().chain([0]).collect::<Vec<_>>());
        assert_eq!(
            drop_url(" https://example.org/中文?q=1\r\n").unwrap().items,
            ["https://example.org/中文?q=1"]
        );
        assert!(drop_url("javascript:alert(1)").is_none());
        assert!(drop_url(r"C:\danger.exe").is_none());
        assert!(drop_url("http://a\nhttp://b").is_none());
        assert!(Payload::url(&[1, 2]).is_none());
        assert_eq!(effect(DROPEFFECT_MOVE, true), DROPEFFECT_NONE);
        assert_eq!(
            effect(DROPEFFECT_COPY | DROPEFFECT_LINK, true),
            DROPEFFECT_COPY
        );
        assert_eq!(effect(DROPEFFECT_LINK, true), DROPEFFECT_LINK);
        assert_eq!(effect(DROPEFFECT_COPY, false), DROPEFFECT_NONE);
    }
}
