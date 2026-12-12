//! Writes WebP files with libwebp, Google's own encoder, which libwebp-sys builds from the source it
//! carries. This is all of the C in the processor, and all of its `unsafe` apart from a few calls into the
//! operating system in `confine.rs`. Nothing an uploader sent gets here as bytes: what is encoded are
//! pixels that were decoded, cropped and resized in Rust.

use std::ffi::{c_int, c_void, CStr};
use std::mem::MaybeUninit;
use std::ptr::{self, NonNull};

use image::RgbaImage;
use libwebp_sys as sys;

/// 0 (smallest file) to 100 (best picture). 80 is where a WebP stops visibly differing from its source.
const STILL_QUALITY: f32 = 80.0;

/// An animation is many pictures, each seen for a moment.
const ANIMATION_QUALITY: f32 = 75.0;

/// Encodes one picture as a lossy WebP. Transparency is kept, and costs nothing where there is none.
pub fn encode_still(image: &RgbaImage) -> Result<Vec<u8>, String> {
    let config = config(STILL_QUALITY)?;
    let mut picture = Picture::new(image)?;

    let mut writer = MaybeUninit::<sys::WebPMemoryWriter>::uninit();
    // SAFETY: WebPMemoryWriterInit initializes every field of the writer it is given.
    let mut writer = unsafe {
        sys::WebPMemoryWriterInit(writer.as_mut_ptr());
        writer.assume_init()
    };
    picture.0.writer = Some(sys::WebPMemoryWrite);
    picture.0.custom_ptr = ptr::from_mut(&mut writer).cast::<c_void>();

    // SAFETY: the config and the picture were initialized by libwebp, and the picture's writer and the
    // memory writer it points to both outlive the call.
    let ok = unsafe { sys::WebPEncode(&config, &mut picture.0) };

    let result = if ok == 0 {
        Err(format!("libwebp could not encode the image: {:?}", picture.0.error_code))
    } else if writer.mem.is_null() || writer.size == 0 {
        Err("libwebp encoded the image to nothing".to_owned())
    } else {
        // SAFETY: after a successful encode, `mem` points to `size` bytes that the writer owns.
        Ok(unsafe { std::slice::from_raw_parts(writer.mem, writer.size) }.to_vec())
    };

    // SAFETY: the writer was initialized above and is not used afterwards.
    unsafe { sys::WebPMemoryWriterClear(&mut writer) };

    result
}

/// An animated WebP in the making. Frames are handed over one at a time and need not be kept.
pub struct AnimationEncoder {
    encoder: NonNull<sys::WebPAnimEncoder>,
    config: sys::WebPConfig,
    width: u32,
    height: u32,
}

impl AnimationEncoder {
    /// Every frame must be `width` by `height`. The animation repeats forever.
    pub fn new(width: u32, height: u32) -> Result<Self, String> {
        let config = config(ANIMATION_QUALITY)?;
        let (canvas_width, canvas_height) = (dimension(width)?, dimension(height)?);

        let mut options = MaybeUninit::<sys::WebPAnimEncoderOptions>::uninit();
        // SAFETY: on success the options are fully initialized, and are only read after that. They ask
        // for an animation that loops forever, which is libwebp's default.
        let encoder = unsafe {
            if sys::WebPAnimEncoderOptionsInitInternal(options.as_mut_ptr(), sys::WEBP_MUX_ABI_VERSION as c_int) == 0 {
                return Err("libwebp refused its own animation options: version mismatch".to_owned());
            }
            sys::WebPAnimEncoderNewInternal(canvas_width, canvas_height, options.as_ptr(), sys::WEBP_MUX_ABI_VERSION as c_int)
        };

        let encoder = NonNull::new(encoder).ok_or_else(|| "libwebp could not create an animation encoder".to_owned())?;
        Ok(Self { encoder, config, width, height })
    }

    /// Adds a frame that is shown from `timestamp_ms` on, counted from the start of the animation.
    pub fn add_frame(&mut self, image: &RgbaImage, timestamp_ms: i32) -> Result<(), String> {
        if image.dimensions() != (self.width, self.height) {
            return Err(format!("a frame is {}x{} in an animation of {}x{}", image.width(), image.height(), self.width, self.height));
        }

        let mut picture = Picture::new(image)?;
        // SAFETY: the encoder is alive, the picture and the config were initialized by libwebp, and
        // libwebp keeps its own copy of the frame.
        let ok = unsafe { sys::WebPAnimEncoderAdd(self.encoder.as_ptr(), &mut picture.0, timestamp_ms, &self.config) };
        if ok == 0 {
            return Err(format!("libwebp could not add a frame: {}", self.last_error()));
        }

        Ok(())
    }

    /// Ends the animation at `end_timestamp_ms`, which is when the last frame has been shown for long
    /// enough, and returns the file.
    pub fn finish(self, end_timestamp_ms: i32) -> Result<Vec<u8>, String> {
        // SAFETY: a null frame is how libwebp is told that there are no more of them.
        let ok = unsafe { sys::WebPAnimEncoderAdd(self.encoder.as_ptr(), ptr::null_mut(), end_timestamp_ms, ptr::null()) };
        if ok == 0 {
            return Err(format!("libwebp could not end the animation: {}", self.last_error()));
        }

        let mut data = sys::WebPData::default();
        // SAFETY: the encoder is alive and `data` is an empty WebPData for libwebp to fill.
        let ok = unsafe { sys::WebPAnimEncoderAssemble(self.encoder.as_ptr(), &mut data) };

        let result = if ok == 0 {
            Err(format!("libwebp could not assemble the animation: {}", self.last_error()))
        } else if data.bytes.is_null() || data.size == 0 {
            Err("libwebp assembled the animation to nothing".to_owned())
        } else {
            // SAFETY: after a successful assemble, `bytes` points to `size` bytes that `data` owns.
            Ok(unsafe { std::slice::from_raw_parts(data.bytes, data.size) }.to_vec())
        };

        // SAFETY: `data` is either still empty or holds memory libwebp allocated for it.
        unsafe { sys::WebPDataClear(&mut data) };

        result
    }

    fn last_error(&self) -> String {
        // SAFETY: the encoder is alive, and the message it returns is a C string it owns.
        unsafe {
            let message = sys::WebPAnimEncoderGetError(self.encoder.as_ptr());
            if message.is_null() { "unknown error".to_owned() } else { CStr::from_ptr(message).to_string_lossy().into_owned() }
        }
    }
}

impl Drop for AnimationEncoder {
    fn drop(&mut self) {
        // SAFETY: the encoder came from WebPAnimEncoderNewInternal and is deleted exactly once.
        unsafe { sys::WebPAnimEncoderDelete(self.encoder.as_ptr()) };
    }
}

/// A picture libwebp holds its own copy of, freed when it goes out of scope.
struct Picture(sys::WebPPicture);

impl Picture {
    fn new(image: &RgbaImage) -> Result<Self, String> {
        let (width, height) = (dimension(image.width())?, dimension(image.height())?);

        let mut picture = MaybeUninit::<sys::WebPPicture>::uninit();
        // SAFETY: on success the picture is fully initialized, and is only read after that.
        let mut picture = unsafe {
            if sys::WebPPictureInitInternal(picture.as_mut_ptr(), sys::WEBP_ENCODER_ABI_VERSION as c_int) == 0 {
                return Err("libwebp refused its own picture: version mismatch".to_owned());
            }
            Picture(picture.assume_init())
        };
        picture.0.use_argb = 1;
        picture.0.width = width;
        picture.0.height = height;

        // SAFETY: an RgbaImage holds exactly width * height * 4 bytes, rows following one another
        // without padding, which is what the stride says. libwebp copies them.
        let ok = unsafe { sys::WebPPictureImportRGBA(&mut picture.0, image.as_raw().as_ptr(), width * 4) };
        if ok == 0 {
            return Err(format!("libwebp could not take the pixels: {:?}", picture.0.error_code));
        }

        Ok(picture)
    }
}

impl Drop for Picture {
    fn drop(&mut self) {
        // SAFETY: the picture was initialized by libwebp, and freeing one that holds nothing is allowed.
        unsafe { sys::WebPPictureFree(&mut self.0) };
    }
}

fn config(quality: f32) -> Result<sys::WebPConfig, String> {
    let mut config = MaybeUninit::<sys::WebPConfig>::uninit();
    // SAFETY: on success the config is fully initialized, and is only read after that.
    let config = unsafe {
        if sys::WebPConfigInitInternal(config.as_mut_ptr(), sys::WebPPreset::WEBP_PRESET_DEFAULT, quality, sys::WEBP_ENCODER_ABI_VERSION as c_int) == 0 {
            return Err("libwebp refused its own configuration: version mismatch".to_owned());
        }
        config.assume_init()
    };

    // SAFETY: the config was initialized above.
    if unsafe { sys::WebPValidateConfig(&config) } == 0 {
        return Err("libwebp refused its own configuration".to_owned());
    }

    Ok(config)
}

/// A side length as libwebp takes it. A WebP cannot be larger than this in either direction.
fn dimension(pixels: u32) -> Result<c_int, String> {
    if pixels == 0 || pixels > sys::WEBP_MAX_DIMENSION {
        return Err(format!("a WebP cannot be {pixels} pixels wide or high"));
    }

    Ok(pixels as c_int)
}
