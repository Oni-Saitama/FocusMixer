//! Thin layer over GDI+ for what is drawn without Slint: overlay and tray menu.
//! A failed call only draws nothing, so the status codes are not checked.
use crate::engine::IconImage;
use crate::lang;
use crate::theme::Argb;
use std::ptr::null_mut;
use std::sync::Once;
use windows::Win32::Graphics::Gdi::HDC;
use windows::Win32::Graphics::GdiPlus::*;
use windows::core::HSTRING;

pub const PREMULTIPLIED: i32 = 0xE200B;
const STRAIGHT: i32 = 0x26200A;

#[derive(Clone, Copy)]
pub struct Rect(pub f32, pub f32, pub f32, pub f32); // x, y, width, height

#[derive(Clone, Copy, PartialEq)]
pub enum Align {
    Left,
    Center,
    Right,
}

pub struct Canvas {
    g: *mut GpGraphics,
    bitmap: *mut GpBitmap,
}

impl Drop for Canvas {
    fn drop(&mut self) {
        unsafe {
            GdipDeleteGraphics(self.g);
            if !self.bitmap.is_null() {
                GdipDisposeImage(self.bitmap as _);
            }
        }
    }
}

impl Canvas {
    fn new(g: *mut GpGraphics, bitmap: *mut GpBitmap) -> Canvas {
        unsafe {
            GdipSetSmoothingMode(g, SmoothingModeAntiAlias);
            GdipSetPixelOffsetMode(g, PixelOffsetModeHighQuality);
            GdipSetInterpolationMode(g, InterpolationModeHighQualityBicubic);
            GdipSetTextRenderingHint(g, TextRenderingHintAntiAliasGridFit);
        }
        Canvas { g, bitmap }
    }

    /// Letters at their exact position: at small sizes the pixel grid makes the gaps in shortened text too wide.
    pub fn use_exact_spacing(&self) {
        unsafe { GdipSetTextRenderingHint(self.g, TextRenderingHintAntiAlias) };
    }

    pub fn on_dc(dc: HDC) -> Canvas {
        startup();
        let mut g = null_mut();
        unsafe { GdipCreateFromHDC(dc, &mut g) };
        Canvas::new(g, null_mut())
    }

    /// Draws into 32-bit BGRA pixels.
    ///
    /// # Safety
    /// `pixels` must hold width × height × 4 bytes and outlive the canvas.
    pub unsafe fn on_pixels(width: i32, height: i32, format: i32, pixels: *mut u8) -> Canvas {
        startup();
        let (mut bitmap, mut g) = (null_mut(), null_mut());
        unsafe {
            GdipCreateBitmapFromScan0(width, height, width * 4, format, Some(pixels), &mut bitmap);
            GdipGetImageGraphicsContext(bitmap as _, &mut g);
        }
        Canvas::new(g, bitmap)
    }

    fn with_path(r: Rect, radius: f32, f: impl FnOnce(*mut GpPath)) {
        let Rect(x, y, w, h) = r;
        let d = (radius * 2.0).min(w).min(h);
        let mut path = null_mut();
        unsafe {
            GdipCreatePath(FillModeAlternate, &mut path);
            GdipAddPathArc(path, x, y, d, d, 180.0, 90.0);
            GdipAddPathArc(path, x + w - d, y, d, d, 270.0, 90.0);
            GdipAddPathArc(path, x + w - d, y + h - d, d, d, 0.0, 90.0);
            GdipAddPathArc(path, x, y + h - d, d, d, 90.0, 90.0);
            GdipClosePathFigure(path);
            f(path);
            GdipDeletePath(path);
        }
    }

    fn with_brush(color: Argb, f: impl FnOnce(*mut GpBrush)) {
        let mut b = null_mut();
        unsafe {
            GdipCreateSolidFill(color, &mut b);
            f(b as _);
            GdipDeleteBrush(b as _);
        }
    }

    pub fn fill(&self, r: Rect, radius: f32, color: Argb) {
        Self::with_brush(color, |b| Self::with_path(r, radius, |p| unsafe { _ = GdipFillPath(self.g, b, p) }));
    }

    pub fn outline(&self, r: Rect, radius: f32, width: f32, color: Argb) {
        let mut pen = null_mut();
        unsafe {
            GdipCreatePen1(color, width, UnitPixel, &mut pen);
            Self::with_path(r, radius, |p| _ = GdipDrawPath(self.g, pen, p));
            GdipDeletePen(pen);
        }
    }

    pub fn image(&self, icon: &IconImage, r: Rect) {
        let mut bgra = icon.rgba.clone();
        bgra.chunks_exact_mut(4).for_each(|p| p.swap(0, 2));
        let mut img = null_mut();
        unsafe {
            GdipCreateBitmapFromScan0(icon.width as i32, icon.height as i32, icon.width as i32 * 4, STRAIGHT, Some(bgra.as_ptr()), &mut img);
            GdipDrawImageRect(self.g, img as _, r.0, r.1, r.2, r.3);
            GdipDisposeImage(img as _);
        }
    }

    /// One line of text, vertically centered, cut off with "…". Returns its width; without a color it is only measured.
    pub fn text(&self, s: &str, family: &str, size: f32, bold: bool, r: Rect, align: Align, color: Option<Argb>) -> f32 {
        let text = HSTRING::from(s);
        let rect = RectF { X: r.0, Y: r.1, Width: r.2, Height: r.3 };
        let mut size_out = RectF::default();
        let (mut fam, mut font, mut fmt) = (null_mut(), null_mut(), null_mut());
        unsafe {
            for name in [family, "Segoe UI", "Arial"] {
                if GdipCreateFontFamilyFromName(&HSTRING::from(name), null_mut(), &mut fam) == Ok {
                    break;
                }
            }
            GdipCreateFont(fam, size, if bold { FontStyleBold.0 } else { FontStyleRegular.0 }, UnitPixel, &mut font);
            GdipCreateStringFormat(StringFormatFlagsNoWrap.0, 0, &mut fmt);
            GdipSetStringFormatTrimming(fmt, StringTrimmingEllipsisCharacter);
            GdipSetStringFormatLineAlign(fmt, StringAlignmentCenter);
            let a = match align {
                Align::Left => StringAlignmentNear,
                Align::Center => StringAlignmentCenter,
                Align::Right => StringAlignmentFar,
            };
            GdipSetStringFormatAlign(fmt, a);
            GdipMeasureString(self.g, &text, -1, font, &rect, fmt, &mut size_out, null_mut(), null_mut());
            if let Some(c) = color {
                Self::with_brush(c, |b| _ = GdipDrawString(self.g, &text, -1, font, &rect, fmt, b));
            }
            GdipDeleteStringFormat(fmt);
            GdipDeleteFont(font);
            GdipDeleteFontFamily(fam);
        }
        size_out.Width
    }
}

fn startup() {
    static ONCE: Once = Once::new();
    ONCE.call_once(|| {
        let input = GdiplusStartupInput { GdiplusVersion: 1, ..Default::default() };
        let mut token = 0;
        unsafe { GdiplusStartup(&mut token, &input, null_mut()) };
    });
}

/// Japanese and Chinese need their own fonts, otherwise boxes appear.
pub fn font() -> &'static str {
    match lang::code().as_str() {
        "ja" => "Yu Gothic UI",
        "zh" => "Microsoft YaHei UI",
        _ => "Segoe UI Variable Text",
    }
}

/// Symbols: Windows 11 has the newer font, Windows 10 the older one with the same codes.
pub fn icon_font() -> &'static str {
    static FONT: std::sync::LazyLock<&str> = std::sync::LazyLock::new(|| {
        startup();
        let mut fam = null_mut();
        unsafe {
            if GdipCreateFontFamilyFromName(windows::core::w!("Segoe Fluent Icons"), null_mut(), &mut fam) != Ok {
                return "Segoe MDL2 Assets";
            }
            GdipDeleteFontFamily(fam);
        }
        "Segoe Fluent Icons"
    });
    *FONT
}
