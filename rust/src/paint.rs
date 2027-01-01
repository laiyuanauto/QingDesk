use std::{collections::HashMap, mem::size_of, path::Path, ptr::null_mut};
use windows::{
    core::{w, Owned, HSTRING, PCWSTR},
    Win32::{
        Foundation::*,
        Graphics::{Gdi::*, GdiPlus as gp},
        UI::{
            Shell::{SHGetFileInfoW, SHFILEINFOW, SHGFI_ICON, SHGFI_LARGEICON},
            WindowsAndMessaging::*,
        },
    },
};

pub struct Graphics(usize);
impl Graphics {
    pub fn init() -> Result<Self, String> {
        let mut token = 0;
        let input = gp::GdiplusStartupInput {
            GdiplusVersion: 1,
            ..Default::default()
        };
        if unsafe { gp::GdiplusStartup(&mut token, &input, null_mut()) } != gp::Ok {
            return Err("无法初始化 GDI+".into());
        }
        Ok(Self(token))
    }
}
impl Drop for Graphics {
    fn drop(&mut self) {
        unsafe { gp::GdiplusShutdown(self.0) }
    }
}

const PARGB32: i32 = 0x000e200b;

struct Image(*mut gp::GpImage);
impl Drop for Image {
    fn drop(&mut self) {
        unsafe {
            gp::GdipDisposeImage(self.0);
        }
    }
}

// GetIconInfo returns independent color and AND mask bitmaps. Read both as
// top-down BGRA so a one-bit mask never writes zeros into the layered window.
unsafe fn pixels(bitmap: HBITMAP) -> Option<(BITMAP, Vec<u32>)> {
    let mut meta = BITMAP::default();
    let length = size_of::<BITMAP>() as i32;
    if GetObjectW(
        bitmap.into(),
        length,
        Some((&mut meta as *mut BITMAP).cast()),
    ) != length
        || !(1..=512).contains(&meta.bmWidth)
        || !(1..=1024).contains(&meta.bmHeight)
    {
        return None;
    }
    let mut info = BITMAPINFO {
        bmiHeader: BITMAPINFOHEADER {
            biSize: size_of::<BITMAPINFOHEADER>() as u32,
            biWidth: meta.bmWidth,
            biHeight: -meta.bmHeight,
            biPlanes: 1,
            biBitCount: 32,
            ..Default::default()
        },
        ..Default::default()
    };
    let mut data = vec![0u32; (meta.bmWidth * meta.bmHeight) as usize];
    let dc = CreateCompatibleDC(None);
    if dc.is_invalid() {
        return None;
    }
    let rows = GetDIBits(
        dc,
        bitmap,
        0,
        meta.bmHeight as u32,
        Some(data.as_mut_ptr().cast()),
        &mut info,
        DIB_RGB_COLORS,
    );
    let _ = DeleteDC(dc);
    (rows == meta.bmHeight).then_some((meta, data))
}

impl Image {
    fn load(path: &str) -> Option<Self> {
        if !crate::shell::local(Path::new(path)) {
            return None;
        }
        let file = HSTRING::from(path);
        let mut img = null_mut();
        unsafe {
            if std::path::Path::new(path).extension().is_some_and(|ext| {
                ["png", "jpg", "jpeg", "bmp"]
                    .iter()
                    .any(|name| ext.eq_ignore_ascii_case(name))
            }) {
                if gp::GdipCreateBitmapFromFile(&file, &mut img) != gp::Ok {
                    return None;
                }
                Image(img.cast()).thumbnail()
            } else {
                let mut info = SHFILEINFOW::default();
                if SHGetFileInfoW(
                    &file,
                    Default::default(),
                    Some(&mut info),
                    size_of::<SHFILEINFOW>() as u32,
                    SHGFI_ICON | SHGFI_LARGEICON,
                ) == 0
                {
                    return None;
                }
                let icon = Owned::new(info.hIcon);
                Self::from_icon(*icon)
            }
        }
    }

    unsafe fn from_icon(icon: HICON) -> Option<Self> {
        let mut info = ICONINFO::default();
        GetIconInfo(icon, &mut info).ok()?;
        let mask = Owned::new(info.hbmMask);
        let color = (!info.hbmColor.is_invalid()).then(|| Owned::new(info.hbmColor));
        let (width, height, mut data) = if let Some(color) = color {
            let (meta, mut data) = pixels(*color)?;
            if meta.bmBitsPixel < 32 || data.iter().all(|p| p >> 24 == 0) {
                let (bounds, mask) = pixels(*mask)?;
                if meta.bmWidth != bounds.bmWidth || meta.bmHeight != bounds.bmHeight {
                    return None;
                }
                apply_mask(&mut data, &mask);
            } else {
                // Keep real shell alpha, including antialiased edges.
                for px in &mut data {
                    if *px >> 24 == 0 {
                        *px = 0
                    }
                }
            }
            (meta.bmWidth, meta.bmHeight, data)
        } else {
            // Monochrome icons stack the AND mask above their XOR color plane.
            let (meta, mut bits) = pixels(*mask)?;
            if meta.bmHeight % 2 != 0 {
                return None;
            }
            let mut color = bits.split_off(bits.len() / 2);
            apply_mask(&mut color, &bits);
            (meta.bmWidth, meta.bmHeight / 2, color)
        };
        let mut image = null_mut();
        if gp::GdipCreateBitmapFromScan0(
            width,
            height,
            width * 4,
            PARGB32,
            Some(data.as_mut_ptr().cast()),
            &mut image,
        ) != gp::Ok
        {
            return None;
        }
        // Scan0 borrows data, so keep only a detached copy in the cache.
        Self(image.cast()).thumbnail()
    }

    // The decoder keeps its source file open. Cache only an independent, bounded bitmap.
    fn thumbnail(self) -> Option<Self> {
        unsafe {
            let (mut width, mut height) = (0.0, 0.0);
            if gp::GdipGetImageDimension(self.0, &mut width, &mut height) != gp::Ok
                || width <= 0.0
                || height <= 0.0
            {
                return None;
            }
            let side = width.max(height).min(128.0) as i32;
            let scale = side as f32 / width.max(height);
            let w = (width * scale).round().max(1.0) as i32;
            let h = (height * scale).round().max(1.0) as i32;
            let mut bitmap = null_mut();
            if gp::GdipCreateBitmapFromScan0(side, side, 0, PARGB32, None, &mut bitmap) != gp::Ok {
                return None;
            }
            let thumbnail = Self(bitmap.cast());
            let mut g = null_mut();
            if gp::GdipGetImageGraphicsContext(thumbnail.0, &mut g) != gp::Ok {
                return None;
            }
            gp::GdipSetInterpolationMode(g, gp::InterpolationModeHighQualityBicubic);
            let ok = gp::GdipGraphicsClear(g, 0) == gp::Ok
                && gp::GdipDrawImageRectI(g, self.0, (side - w) / 2, (side - h) / 2, w, h)
                    == gp::Ok;
            gp::GdipDeleteGraphics(g);
            ok.then_some(thumbnail)
        }
    }
}

fn apply_mask(color: &mut [u32], mask: &[u32]) {
    for (px, and) in color.iter_mut().zip(mask) {
        *px = if and & 0x00ff_ffff == 0 {
            *px | 0xff00_0000
        } else {
            0
        };
    }
}

#[derive(Default)]
pub struct Icons(HashMap<String, Option<Image>>);
impl Icons {
    pub fn retain(&mut self, used: impl Fn(&str) -> bool) {
        self.0.retain(|k, _| used(k));
    }
}

// A top-down, premultiplied BGRA DIB can be presented without taking a screenshot
// of the user's desktop or applying transparency to the text.
pub struct Canvas {
    dc: HDC,
    dib: HBITMAP,
    old: HGDIOBJ,
    bitmap: *mut gp::GpBitmap,
    g: *mut gp::GpGraphics,
    fmt: *mut gp::GpStringFormat,
    scale: f32,
    size: SIZE,
}
pub const INK: u32 = 0xff172334;
impl Canvas {
    pub fn blit(&self, dc: HDC) {
        unsafe {
            gp::GdipFlush(self.g, gp::FlushIntentionSync);
            let _ = BitBlt(
                dc,
                0,
                0,
                self.size.cx,
                self.size.cy,
                Some(self.dc),
                0,
                0,
                SRCCOPY,
            );
        }
    }
    pub fn cover(&self, bytes: &[u8], x: i32, y: i32, size: i32) {
        unsafe {
            let Some(stream) = windows::Win32::UI::Shell::SHCreateMemStream(Some(bytes)) else {
                return;
            };
            let mut raw = null_mut();
            if gp::GdipLoadImageFromStream(&stream, &mut raw) == gp::Ok {
                let img = Image(raw);
                gp::GdipDrawImageRectI(
                    self.g,
                    img.0,
                    self.px(x),
                    self.px(y),
                    self.px(size),
                    self.px(size),
                );
            }
        }
    }
    pub fn new(width: i32, height: i32, scale: f32) -> Result<Self, String> {
        let px = |x| (x as f32 * scale).round() as i32;
        let size = SIZE {
            cx: px(width),
            cy: px(height),
        };
        let bmi = BITMAPINFO {
            bmiHeader: BITMAPINFOHEADER {
                biSize: size_of::<BITMAPINFOHEADER>() as u32,
                biWidth: size.cx,
                biHeight: -size.cy,
                biPlanes: 1,
                biBitCount: 32,
                ..Default::default()
            },
            ..Default::default()
        };
        unsafe {
            let mut bits = null_mut();
            let dib = CreateDIBSection(None, &bmi, DIB_RGB_COLORS, &mut bits, None, 0)
                .map_err(|e| e.to_string())?;
            let dc = CreateCompatibleDC(None);
            if dc.is_invalid() {
                let _ = DeleteObject(dib.into());
                return Err("创建画布失败".into());
            }
            let old = SelectObject(dc, dib.into());
            if old.is_invalid() {
                let _ = DeleteDC(dc);
                let _ = DeleteObject(dib.into());
                return Err("无法选择画布位图".into());
            }
            let mut c = Self {
                dc,
                dib,
                old,
                bitmap: null_mut(),
                g: null_mut(),
                fmt: null_mut(),
                scale,
                size,
            };
            if gp::GdipCreateBitmapFromScan0(
                size.cx,
                size.cy,
                size.cx * 4,
                PARGB32,
                Some(bits.cast()),
                &mut c.bitmap,
            ) != gp::Ok
                || gp::GdipGetImageGraphicsContext(c.bitmap.cast(), &mut c.g) != gp::Ok
                || gp::GdipCreateStringFormat(gp::StringFormatFlagsNoWrap.0, 0, &mut c.fmt)
                    != gp::Ok
            {
                return Err("创建桌面图层失败".into());
            }
            gp::GdipGraphicsClear(c.g, 0);
            gp::GdipSetSmoothingMode(c.g, gp::SmoothingModeAntiAlias);
            gp::GdipSetTextRenderingHint(c.g, gp::TextRenderingHintAntiAliasGridFit);
            gp::GdipSetInterpolationMode(c.g, gp::InterpolationModeHighQualityBicubic);
            gp::GdipSetStringFormatAlign(c.fmt, gp::StringAlignmentCenter);
            gp::GdipSetStringFormatLineAlign(c.fmt, gp::StringAlignmentCenter);
            Ok(c)
        }
    }
    fn px(&self, v: i32) -> i32 {
        (v as f32 * self.scale).round() as i32
    }
    pub fn annulus(&self, center: i32, inner: i32, outer: i32, from: u32, to: u32) {
        // Both ellipses share a path. The even-odd fill leaves the centre untouched.
        unsafe {
            let mut path = null_mut();
            if gp::GdipCreatePath(gp::FillModeAlternate, &mut path) != gp::Ok {
                return;
            }
            for radius in [outer, inner] {
                let start = self.px(center - radius);
                let size = self.px(center + radius) - start;
                if gp::GdipAddPathEllipseI(path, start, start, size, size) != gp::Ok {
                    gp::GdipDeletePath(path);
                    return;
                }
            }
            let point = |d| gp::Point {
                X: self.px(center + d),
                Y: self.px(center + d),
            };
            let mut brush = null_mut();
            if gp::GdipCreateLineBrushI(
                &point(-outer),
                &point(outer),
                from,
                to,
                gp::WrapModeTileFlipXY,
                &mut brush,
            ) == gp::Ok
            {
                gp::GdipFillPath(self.g, brush.cast(), path);
                gp::GdipDeleteBrush(brush.cast());
            }
            gp::GdipDeletePath(path);
        }
    }
    #[cfg(test)]
    pub fn pixel(&self, x: i32, y: i32) -> u32 {
        let mut color = 0;
        unsafe {
            gp::GdipFlush(self.g, gp::FlushIntentionSync);
            assert_eq!(
                gp::GdipBitmapGetPixel(self.bitmap, self.px(x), self.px(y), &mut color),
                gp::Ok
            );
        }
        color
    }
    pub fn rect(&self, x: i32, y: i32, w: i32, h: i32, r: i32, color: u32) {
        let (x, y, w, h, d) = (
            self.px(x),
            self.px(y),
            self.px(w),
            self.px(h),
            self.px(r * 2),
        );
        if w <= 0 || h <= 0 {
            return;
        }
        unsafe {
            let mut brush = null_mut();
            if gp::GdipCreateSolidFill(color, &mut brush) != gp::Ok {
                return;
            }
            let mut path = null_mut();
            if d > 0 && gp::GdipCreatePath(gp::FillModeWinding, &mut path) == gp::Ok {
                for (l, t, a) in [
                    (x, y, 180.),
                    (x + w - d, y, 270.),
                    (x + w - d, y + h - d, 0.),
                    (x, y + h - d, 90.),
                ] {
                    gp::GdipAddPathArcI(path, l, t, d, d, a, 90.);
                }
                gp::GdipClosePathFigure(path);
                gp::GdipFillPath(self.g, brush.cast(), path);
                gp::GdipDeletePath(path);
            } else {
                gp::GdipFillRectangleI(self.g, brush.cast(), x, y, w, h);
            }
            gp::GdipDeleteBrush(brush.cast());
        }
    }
    #[allow(clippy::too_many_arguments)]
    pub fn text(&self, x: i32, y: i32, width: i32, height: i32, text: &str, size: i32, color: u32) {
        self.label(
            x,
            y,
            width,
            height,
            text,
            size,
            color,
            w!("Microsoft YaHei UI"),
        )
    }
    pub fn line(&self, x1: i32, y1: i32, x2: i32, y2: i32, width: i32, color: u32) {
        unsafe {
            let mut pen = null_mut();
            if gp::GdipCreatePen1(color, width as f32 * self.scale, gp::UnitPixel, &mut pen)
                == gp::Ok
            {
                gp::GdipDrawLineI(
                    self.g,
                    pen,
                    self.px(x1),
                    self.px(y1),
                    self.px(x2),
                    self.px(y2),
                );
                gp::GdipDeletePen(pen);
            }
        }
    }
    #[allow(clippy::too_many_arguments)]
    pub fn left(&self, x: i32, y: i32, width: i32, height: i32, text: &str, size: i32, color: u32) {
        unsafe {
            gp::GdipSetStringFormatAlign(self.fmt, gp::StringAlignmentNear);
            gp::GdipSetStringFormatTrimming(self.fmt, gp::StringTrimmingEllipsisCharacter);
            self.text(x, y, width, height, text, size, color);
            gp::GdipSetStringFormatAlign(self.fmt, gp::StringAlignmentCenter);
        }
    }
    pub fn glyph(&self, x: i32, y: i32, width: i32, height: i32, text: &str, size: i32) {
        self.label(
            x,
            y,
            width,
            height,
            text,
            size,
            INK,
            w!("Segoe MDL2 Assets"),
        )
    }
    #[allow(clippy::too_many_arguments)]
    fn label(
        &self,
        x: i32,
        y: i32,
        w: i32,
        h: i32,
        text: &str,
        size: i32,
        color: u32,
        name: PCWSTR,
    ) {
        let mut family = null_mut();
        let mut font = null_mut();
        let mut brush = null_mut();
        let rect = gp::RectF {
            X: self.px(x) as f32,
            Y: self.px(y) as f32,
            Width: self.px(w) as f32,
            Height: self.px(h) as f32,
        };
        unsafe {
            if gp::GdipCreateFontFamilyFromName(name, null_mut(), &mut family) != gp::Ok
                && gp::GdipCreateFontFamilyFromName(w!("Segoe UI"), null_mut(), &mut family)
                    != gp::Ok
            {
                return;
            }
            if gp::GdipCreateFont(
                family,
                size as f32 * self.scale,
                0,
                gp::UnitPixel,
                &mut font,
            ) == gp::Ok
            {
                if gp::GdipCreateSolidFill(color, &mut brush) == gp::Ok {
                    gp::GdipDrawString(
                        self.g,
                        &HSTRING::from(text),
                        -1,
                        font,
                        &rect,
                        self.fmt,
                        brush.cast(),
                    );
                    gp::GdipDeleteBrush(brush.cast());
                }
                gp::GdipDeleteFont(font);
            }
            gp::GdipDeleteFontFamily(family);
        }
    }
    pub fn icon(&self, cache: &mut Icons, path: &str, x: i32, y: i32, size: i32) -> bool {
        let Some(img) = cache
            .0
            .entry(path.into())
            .or_insert_with(|| Image::load(path))
        else {
            return false;
        };
        unsafe {
            let (left, top, side) = (self.px(x), self.px(y), self.px(size));
            gp::GdipDrawImageRectI(self.g, img.0, left, top, side, side) == gp::Ok
        }
    }
    pub fn show(&self, hwnd: HWND, left: i32, top: i32) -> Result<(), String> {
        unsafe {
            gp::GdipFlush(self.g, gp::FlushIntentionSync);
            let blend = BLENDFUNCTION {
                BlendOp: 0,
                BlendFlags: 0,
                SourceConstantAlpha: 255,
                AlphaFormat: 1,
            };
            UpdateLayeredWindow(
                hwnd,
                None,
                Some(&POINT { x: left, y: top }),
                Some(&self.size),
                Some(self.dc),
                Some(&POINT::default()),
                COLORREF(0),
                Some(&blend),
                ULW_ALPHA,
            )
            .map_err(|e| e.to_string())
        }
    }
}
impl Drop for Canvas {
    fn drop(&mut self) {
        unsafe {
            if !self.fmt.is_null() {
                gp::GdipDeleteStringFormat(self.fmt);
            }
            if !self.g.is_null() {
                gp::GdipDeleteGraphics(self.g);
            }
            if !self.bitmap.is_null() {
                gp::GdipDisposeImage(self.bitmap.cast());
            }
            SelectObject(self.dc, self.old);
            let _ = DeleteObject(self.dib.into());
            let _ = DeleteDC(self.dc);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn masked_and_alpha_icons_preserve_transparency_on_layered_canvas() {
        let _graphics = Graphics::init().unwrap();
        let mask = [0u8, 255].repeat(16);
        for (bits, xor) in [
            (1, [255u8, 0].repeat(16)),
            (24, [0x30u8, 0x50, 0x70].repeat(16 * 16)),
            (32, [0u8, 0, 64, 128].repeat(16 * 16)),
        ] {
            unsafe {
                let icon = Owned::new(
                    CreateIcon(None, 16, 16, 1, bits, mask.as_ptr(), xor.as_ptr()).unwrap(),
                );
                let mut icons = Icons::default();
                icons
                    .0
                    .insert("synthetic".into(), Some(Image::from_icon(*icon).unwrap()));
                drop(icon);
                let c = Canvas::new(32, 16, 1.).unwrap();
                c.rect(16, 0, 16, 16, 0, 0xff123456);
                assert!(c.icon(&mut icons, "synthetic", 0, 0, 16));
                assert!(c.icon(&mut icons, "synthetic", 16, 0, 16));
                gp::GdipFlush(c.g, gp::FlushIntentionSync);
                let pixel = |x| {
                    let mut p = 0;
                    assert_eq!(gp::GdipBitmapGetPixel(c.bitmap, x, 8, &mut p), gp::Ok);
                    p
                };
                if bits == 32 {
                    assert!(
                        (126..=130).contains(&(pixel(4) >> 24)),
                        "lost alpha: {:08x}",
                        pixel(4)
                    );
                } else {
                    assert_eq!(pixel(4) >> 24, 255, "{bits} bpp opaque pixel");
                    assert_eq!(pixel(12), 0, "{bits} bpp transparent pixel");
                    assert_eq!(pixel(28), 0xff123456, "{bits} bpp background");
                }
            }
        }
    }

    #[test]
    fn thumbnail_is_bounded_and_keeps_aspect_after_source_drops() {
        let _graphics = Graphics::init().unwrap();
        unsafe {
            let thumb = {
                let pixels = vec![0xffff0000_u32; 256 * 128];
                let mut bitmap = null_mut();
                assert_eq!(
                    gp::GdipCreateBitmapFromScan0(
                        256,
                        128,
                        256 * 4,
                        PARGB32,
                        Some(pixels.as_ptr().cast()),
                        &mut bitmap
                    ),
                    gp::Ok
                );
                Image(bitmap.cast()).thumbnail().unwrap()
            };
            let (mut width, mut height) = (0.0, 0.0);
            assert_eq!(
                gp::GdipGetImageDimension(thumb.0, &mut width, &mut height),
                gp::Ok
            );
            assert_eq!((width, height), (128.0, 128.0));
            let mut pixel = 0;
            assert_eq!(
                gp::GdipBitmapGetPixel(thumb.0.cast(), 64, 2, &mut pixel),
                gp::Ok
            );
            assert_eq!(pixel, 0);
            assert_eq!(
                gp::GdipBitmapGetPixel(thumb.0.cast(), 64, 64, &mut pixel),
                gp::Ok
            );
            assert_eq!(pixel, 0xffff0000);
        }
    }
}
