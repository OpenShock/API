//! Turns an uploaded image into an OpenShock avatar.
//!
//! The API runs this as a separate process for every upload, so that decoding a file a stranger sent
//! happens outside the process that holds the database and the sessions. The image comes in on stdin,
//! the avatar goes out on stdout, and the exit code says what happened:
//!
//! | code | meaning                                                        |
//! |------|----------------------------------------------------------------|
//! | 0    | stdout holds the avatar                                        |
//! | 1    | something went wrong in here, see stderr                       |
//! | 2    | not a PNG, JPEG, GIF or WebP image, or a broken one            |
//! | 3    | the image has more pixels per side than allowed                |
//! | 4    | the upload has more bytes than allowed                         |
//! | 5    | the animation has too many frames, or is too large as an avatar |
//!
//! Codes 2 to 5 are the uploader's doing, code 1 and anything else is ours.
//!
//! The avatar is always a WebP. A still image becomes a still one, and so does a GIF with a single frame.
//! An animation (a GIF, an animated PNG or an animated WebP with more than one frame) stays an animation,
//! smaller. Decoding, which is what meets the uploader's bytes, is all Rust. Encoding is libwebp, see
//! `webp.rs`.

mod webp;

use std::io::{self, Cursor, Read, Write};
use std::process::ExitCode;

use image::codecs::gif::GifDecoder;
use image::codecs::jpeg::JpegDecoder;
use image::codecs::png::PngDecoder;
use image::codecs::webp::WebPDecoder;
use image::error::{ImageError, LimitErrorKind};
use image::imageops::{self, FilterType};
use image::{AnimationDecoder, DynamicImage, Frames, ImageDecoder, ImageFormat, ImageReader, Limits};

const EXIT_INTERNAL: u8 = 1;
const EXIT_INVALID_IMAGE: u8 = 2;
const EXIT_DIMENSIONS_TOO_LARGE: u8 = 3;
const EXIT_INPUT_TOO_LARGE: u8 = 4;
const EXIT_ANIMATION_TOO_LARGE: u8 = 5;

/// What decoding may allocate. A 4096x4096 image at 16 bits per channel is 512 MiB decoded, which is
/// more than an avatar is worth: such an image is refused as too large.
const MAX_DECODE_ALLOC_BYTES: u64 = 256 * 1024 * 1024;

/// Most frames an animated avatar may have. Every one of them is decoded, resized and encoded.
const MAX_ANIMATION_FRAMES: usize = 250;

/// Most bytes an animated avatar may have once resized. It is loaded wherever the user is shown.
const MAX_ANIMATION_OUTPUT_BYTES: usize = 8 * 1024 * 1024;

/// Longest a single frame may be shown, in milliseconds. Keeps the animation's clock far from overflowing.
const MAX_FRAME_DELAY_MS: u32 = 60_000;

struct Options {
    /// Side length of the square avatar. Smaller images are cropped but not enlarged.
    size: u32,
    /// Side length of the square avatar when it is an animation, which is far larger per pixel.
    animated_size: u32,
    /// Most pixels per side the upload may have.
    max_dimension: u32,
    /// Most bytes the upload may have.
    max_input_bytes: u64,
}

#[derive(Debug)]
enum Failure {
    InvalidImage(String),
    DimensionsTooLarge(String),
    InputTooLarge,
    AnimationTooLarge(String),
    Internal(String),
}

impl Failure {
    fn exit_code(&self) -> u8 {
        match self {
            Failure::InvalidImage(_) => EXIT_INVALID_IMAGE,
            Failure::DimensionsTooLarge(_) => EXIT_DIMENSIONS_TOO_LARGE,
            Failure::InputTooLarge => EXIT_INPUT_TOO_LARGE,
            Failure::AnimationTooLarge(_) => EXIT_ANIMATION_TOO_LARGE,
            Failure::Internal(_) => EXIT_INTERNAL,
        }
    }

    fn message(&self) -> &str {
        match self {
            Failure::InvalidImage(message) | Failure::DimensionsTooLarge(message) | Failure::AnimationTooLarge(message) | Failure::Internal(message) => message,
            Failure::InputTooLarge => "the upload has more bytes than allowed",
        }
    }
}

fn main() -> ExitCode {
    match run() {
        Ok(()) => ExitCode::SUCCESS,
        Err(failure) => {
            eprintln!("{}", failure.message());
            ExitCode::from(failure.exit_code())
        }
    }
}

fn run() -> Result<(), Failure> {
    let options = parse_args(std::env::args().skip(1)).map_err(Failure::Internal)?;

    let mut input = Vec::new();
    io::stdin()
        .lock()
        .take(options.max_input_bytes + 1)
        .read_to_end(&mut input)
        .map_err(|e| Failure::Internal(format!("reading stdin failed: {e}")))?;

    let avatar = process(&input, &options)?;

    let mut stdout = io::stdout().lock();
    stdout
        .write_all(&avatar)
        .and_then(|()| stdout.flush())
        .map_err(|e| Failure::Internal(format!("writing stdout failed: {e}")))
}

fn parse_args(mut args: impl Iterator<Item = String>) -> Result<Options, String> {
    let mut options = Options { size: 512, animated_size: 256, max_dimension: 4096, max_input_bytes: 10 * 1024 * 1024 };

    while let Some(name) = args.next() {
        let value = args.next().ok_or_else(|| format!("{name} needs a value"))?;
        let number: u64 = value.parse().map_err(|_| format!("{name} needs a number, got '{value}'"))?;
        let dimension = || u32::try_from(number).ok().filter(|n| (1..=16384).contains(n)).ok_or_else(|| format!("{name} must be between 1 and 16384"));

        match name.as_str() {
            "--size" => options.size = dimension()?,
            "--animated-size" => options.animated_size = dimension()?,
            "--max-dimension" => options.max_dimension = dimension()?,
            "--max-input-bytes" => options.max_input_bytes = number,
            _ => return Err(format!("unknown argument '{name}'")),
        }
    }

    Ok(options)
}

/// Decodes `input`, crops it to a centered square and scales that down to the avatar's size. It comes out
/// as a WebP, animated if the input was. Everything the file carried besides its pixels (EXIF, ICC
/// profile, comments) is left behind.
fn process(input: &[u8], options: &Options) -> Result<Vec<u8>, Failure> {
    if input.len() as u64 > options.max_input_bytes {
        return Err(Failure::InputTooLarge);
    }

    let reader = ImageReader::new(Cursor::new(input))
        .with_guessed_format()
        .map_err(|e| Failure::Internal(format!("reading the image header failed: {e}")))?;

    let mut limits = Limits::default();
    limits.max_image_width = Some(options.max_dimension);
    limits.max_image_height = Some(options.max_dimension);
    limits.max_alloc = Some(MAX_DECODE_ALLOC_BYTES);

    // Goes by the file's first bytes, never by a name or content type the uploader chose.
    match reader.format() {
        Some(ImageFormat::Gif) => {
            let mut decoder = GifDecoder::new(Cursor::new(input)).map_err(decode_failure)?;
            decoder.set_limits(limits).map_err(decode_failure)?;
            process_frames(decoder.into_frames(), options)
        }
        Some(ImageFormat::Png) => {
            // With the limits from the start, not set afterwards: reading the header already inflates
            // chunks such as an ICC profile, and only a decoder built with them caps that.
            let decoder = PngDecoder::with_limits(Cursor::new(input), limits).map_err(decode_failure)?;
            if decoder.is_apng().map_err(decode_failure)? {
                process_frames(decoder.apng().map_err(decode_failure)?.into_frames(), options)
            } else {
                process_still(decoder, options)
            }
        }
        Some(ImageFormat::WebP) => {
            let mut decoder = WebPDecoder::new(Cursor::new(input)).map_err(decode_failure)?;
            decoder.set_limits(limits).map_err(decode_failure)?;
            if decoder.has_animation() {
                process_frames(decoder.into_frames(), options)
            } else {
                process_still(decoder, options)
            }
        }
        Some(ImageFormat::Jpeg) => {
            let mut decoder = JpegDecoder::new(Cursor::new(input)).map_err(decode_failure)?;
            decoder.set_limits(limits).map_err(decode_failure)?;
            process_still(decoder, options)
        }
        _ => Err(Failure::InvalidImage("not a PNG, JPEG, GIF or WebP image".to_owned())),
    }
}

fn process_still(mut decoder: impl ImageDecoder, options: &Options) -> Result<Vec<u8>, Failure> {
    // A phone stores a portrait photo sideways and says so in EXIF, which does not survive re-encoding.
    let orientation = decoder.orientation().map_err(decode_failure)?;
    let mut image = DynamicImage::from_decoder(decoder).map_err(decode_failure)?;
    image.apply_orientation(orientation);

    encode_still(&image, options)
}

/// What a GIF, an animated PNG or an animated WebP holds. With one frame it is a still image like any
/// other. With more it stays an animation.
fn process_frames(mut frames: Frames, options: &Options) -> Result<Vec<u8>, Failure> {
    // One frame at a time: each is the whole canvas, and an animation has many.
    let first = match frames.next() {
        Some(frame) => frame.map_err(decode_failure)?,
        None => return Err(Failure::InvalidImage("the image has no frames".to_owned())),
    };
    let second = match frames.next() {
        Some(frame) => frame.map_err(decode_failure)?,
        None => return encode_still(&DynamicImage::ImageRgba8(first.into_buffer()), options),
    };

    let (x, y, side) = centered_square(first.buffer().width(), first.buffer().height())?;
    let avatar_side = side.min(options.animated_size);
    let mut encoder = webp::AnimationEncoder::new(avatar_side, avatar_side).map_err(encode_failure)?;

    // When the frame being added starts to show, counted from the start of the animation.
    let mut timestamp_ms: u32 = 0;

    for (index, frame) in [Ok(first), Ok(second)].into_iter().chain(frames).enumerate() {
        if index >= MAX_ANIMATION_FRAMES {
            return Err(Failure::AnimationTooLarge(format!("the animation has more than {MAX_ANIMATION_FRAMES} frames")));
        }

        let frame = frame.map_err(decode_failure)?;
        let (numerator, denominator) = frame.delay().numer_denom_ms();
        let delay_ms = (numerator / denominator.max(1)).min(MAX_FRAME_DELAY_MS);

        let canvas = frame.into_buffer();
        let mut square = imageops::crop_imm(&canvas, x, y, side, side).to_image();
        if side > avatar_side {
            // Cheaper than what a still image gets, as this runs once per frame.
            square = imageops::resize(&square, avatar_side, avatar_side, FilterType::Triangle);
        }

        // At most 250 frames of at most a minute each, which fits with room to spare.
        encoder.add_frame(&square, timestamp_ms as i32).map_err(encode_failure)?;
        timestamp_ms += delay_ms;
    }

    let output = encoder.finish(timestamp_ms as i32).map_err(encode_failure)?;
    if output.len() > MAX_ANIMATION_OUTPUT_BYTES {
        return Err(Failure::AnimationTooLarge(format!("the animation is larger than {MAX_ANIMATION_OUTPUT_BYTES} bytes as an avatar")));
    }

    Ok(output)
}

fn encode_still(image: &DynamicImage, options: &Options) -> Result<Vec<u8>, Failure> {
    let (x, y, side) = centered_square(image.width(), image.height())?;
    let mut square = image.crop_imm(x, y, side, side);
    if side > options.size {
        square = square.resize_exact(options.size, options.size, FilterType::Lanczos3);
    }

    webp::encode_still(&square.to_rgba8()).map_err(encode_failure)
}

/// Where the largest square in the middle of an image starts, and how long its sides are.
fn centered_square(width: u32, height: u32) -> Result<(u32, u32, u32), Failure> {
    let side = width.min(height);
    if side == 0 {
        return Err(Failure::InvalidImage("the image has no pixels".to_owned()));
    }

    Ok(((width - side) / 2, (height - side) / 2, side))
}

fn encode_failure(error: String) -> Failure {
    Failure::Internal(format!("encoding the avatar failed: {error}"))
}

fn decode_failure(error: ImageError) -> Failure {
    match error {
        ImageError::Limits(limit) => match limit.kind() {
            LimitErrorKind::DimensionError | LimitErrorKind::InsufficientMemory => Failure::DimensionsTooLarge(format!("the image is too large: {limit}")),
            _ => Failure::Internal(format!("decoding hit a limit: {limit}")),
        },
        ImageError::IoError(e) if e.kind() != io::ErrorKind::UnexpectedEof => Failure::Internal(format!("decoding failed: {e}")),
        other => Failure::InvalidImage(format!("the image could not be decoded: {other}")),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use image::codecs::gif::GifEncoder;
    use image::{Frame, Rgb, RgbImage, Rgba, RgbaImage};

    fn options() -> Options {
        Options { size: 64, animated_size: 32, max_dimension: 256, max_input_bytes: 1024 * 1024 }
    }

    fn encode(image: &DynamicImage, format: ImageFormat) -> Vec<u8> {
        let mut bytes = Cursor::new(Vec::new());
        image.write_to(&mut bytes, format).unwrap();
        bytes.into_inner()
    }

    fn gradient(width: u32, height: u32) -> DynamicImage {
        DynamicImage::ImageRgb8(RgbImage::from_fn(width, height, |x, y| Rgb([(x % 256) as u8, (y % 256) as u8, 128])))
    }

    fn is_webp(bytes: &[u8]) -> bool {
        bytes.len() > 12 && &bytes[..4] == b"RIFF" && &bytes[8..12] == b"WEBP"
    }

    fn is_still_webp(bytes: &[u8]) -> bool {
        is_webp(bytes) && !WebPDecoder::new(Cursor::new(bytes)).unwrap().has_animation()
    }

    fn decode_still(bytes: &[u8]) -> RgbaImage {
        assert!(is_still_webp(bytes));
        image::load_from_memory_with_format(bytes, ImageFormat::WebP).unwrap().to_rgba8()
    }

    fn animated_gif(width: u32, height: u32, frames: usize) -> Vec<u8> {
        let mut bytes = Vec::new();
        {
            let mut encoder = GifEncoder::new(&mut bytes);
            for index in 0..frames {
                let shade = (index * 40 % 256) as u8;
                let image = RgbaImage::from_pixel(width, height, Rgba([shade, 255 - shade, 128, 255]));
                encoder.encode_frame(Frame::from_parts(image, 0, 0, image::Delay::from_numer_denom_ms(70, 1))).unwrap();
            }
        }
        bytes
    }

    fn decode_animation(bytes: &[u8]) -> Vec<Frame> {
        assert!(is_webp(bytes));
        let decoder = WebPDecoder::new(Cursor::new(bytes)).unwrap();
        assert!(decoder.has_animation());
        decoder.into_frames().collect_frames().unwrap()
    }

    fn animated_png(width: u32, height: u32, frames: u32) -> Vec<u8> {
        let mut bytes = Vec::new();
        {
            let mut encoder = png::Encoder::new(&mut bytes, width, height);
            encoder.set_color(png::ColorType::Rgba);
            encoder.set_depth(png::BitDepth::Eight);
            encoder.set_animated(frames, 0).unwrap();
            encoder.set_frame_delay(7, 100).unwrap();
            let mut writer = encoder.write_header().unwrap();
            for index in 0..frames {
                let shade = (index * 40 % 256) as u8;
                let pixels = [shade, 255 - shade, 128, 255].repeat((width * height) as usize);
                writer.write_image_data(&pixels).unwrap();
            }
            writer.finish().unwrap();
        }
        bytes
    }

    #[test]
    fn animated_png_stays_an_animation() {
        let avatar = process(&animated_png(120, 60, 4), &options()).unwrap();

        let frames = decode_animation(&avatar);
        assert_eq!(frames.len(), 4);
        assert_eq!(frames[0].buffer().dimensions(), (32, 32));
        assert_eq!(frames[0].delay().numer_denom_ms(), (70, 1));
        // The frames differ, so it is not the first one four times over
        assert_ne!(frames[0].buffer().get_pixel(0, 0), frames[1].buffer().get_pixel(0, 0));
    }

    #[test]
    fn animated_png_with_one_frame_is_a_still_image() {
        let avatar = process(&animated_png(80, 80, 1), &options()).unwrap();
        assert!(is_still_webp(&avatar));
    }

    #[test]
    fn animated_png_with_too_many_pixels_is_refused() {
        let result = process(&animated_png(300, 10, 2), &options());
        assert!(matches!(result, Err(Failure::DimensionsTooLarge(_))));
    }

    #[test]
    fn animated_gif_stays_an_animation() {
        let avatar = process(&animated_gif(120, 60, 5), &options()).unwrap();

        let frames = decode_animation(&avatar);
        assert_eq!(frames.len(), 5);
        // Cropped to a square and scaled down to the animated size
        assert_eq!(frames[0].buffer().dimensions(), (32, 32));
        // The last frame is shown as long as the others, not cut short
        for frame in &frames {
            assert_eq!(frame.delay().numer_denom_ms(), (70, 1));
        }
    }

    #[test]
    fn small_animated_gif_is_not_enlarged() {
        let avatar = process(&animated_gif(20, 10, 2), &options()).unwrap();
        assert_eq!(decode_animation(&avatar)[0].buffer().dimensions(), (10, 10));
    }

    #[test]
    fn gif_with_one_frame_is_a_still_image() {
        let avatar = process(&animated_gif(80, 80, 1), &options()).unwrap();
        assert!(is_still_webp(&avatar));
    }

    #[test]
    fn animation_with_too_many_frames_is_refused() {
        let result = process(&animated_gif(4, 4, MAX_ANIMATION_FRAMES + 1), &options());
        assert!(matches!(result, Err(Failure::AnimationTooLarge(_))));
    }

    #[test]
    fn animated_gif_with_too_many_pixels_is_refused() {
        let result = process(&animated_gif(300, 10, 2), &options());
        assert!(matches!(result, Err(Failure::DimensionsTooLarge(_))));
    }

    #[test]
    fn cut_off_animated_gif_is_an_invalid_image() {
        let gif = animated_gif(80, 80, 4);
        let result = process(&gif[..gif.len() / 2], &options());
        assert!(matches!(result, Err(Failure::InvalidImage(_))));
    }

    #[test]
    fn png_becomes_a_still_webp_of_the_avatar_size() {
        let avatar = process(&encode(&gradient(200, 100), ImageFormat::Png), &options()).unwrap();
        assert_eq!(decode_still(&avatar).dimensions(), (64, 64));

        let small = process(&encode(&gradient(20, 10), ImageFormat::Png), &options()).unwrap();
        assert_eq!(decode_still(&small).dimensions(), (10, 10));
    }

    #[test]
    fn every_accepted_format_is_decoded() {
        for format in [ImageFormat::Png, ImageFormat::Jpeg, ImageFormat::Gif, ImageFormat::WebP] {
            let avatar = process(&encode(&gradient(80, 80), format), &options());
            assert!(avatar.is_ok_and(|a| is_still_webp(&a)), "{format:?}");
        }
    }

    #[test]
    fn transparency_is_kept() {
        let transparent = DynamicImage::ImageRgba8(RgbaImage::from_pixel(80, 80, Rgba([255, 0, 0, 0])));
        let opaque = DynamicImage::ImageRgb8(RgbImage::from_pixel(80, 80, Rgb([255, 0, 0])));

        let with_alpha = process(&encode(&transparent, ImageFormat::Png), &options()).unwrap();
        let without_alpha = process(&encode(&opaque, ImageFormat::Png), &options()).unwrap();

        assert_eq!(decode_still(&with_alpha).get_pixel(32, 32)[3], 0);
        assert_eq!(decode_still(&without_alpha).get_pixel(32, 32)[3], 255);

        // A WebP keeps its transparency in a chunk of its own, which an opaque image has no use for.
        let marker = b"ALPH";
        assert!(with_alpha.windows(marker.len()).any(|w| w == marker));
        assert!(!without_alpha.windows(marker.len()).any(|w| w == marker));
    }

    #[test]
    fn animation_keeps_partial_transparency_and_its_colors() {
        let mut bytes = Vec::new();
        {
            let mut encoder = png::Encoder::new(&mut bytes, 16, 16);
            encoder.set_color(png::ColorType::Rgba);
            encoder.set_depth(png::BitDepth::Eight);
            encoder.set_animated(2, 0).unwrap();
            encoder.set_frame_delay(1, 10).unwrap();
            let mut writer = encoder.write_header().unwrap();
            writer.write_image_data(&[200, 40, 90, 128].repeat(256)).unwrap();
            writer.write_image_data(&[10, 220, 60, 255].repeat(256)).unwrap();
            writer.finish().unwrap();
        }

        let frames = decode_animation(&process(&bytes, &options()).unwrap());

        assert_eq!(frames.len(), 2);
        let half_seen = frames[0].buffer().get_pixel(8, 8);
        assert!(half_seen[3].abs_diff(128) <= 2, "{half_seen:?}");
        assert!(half_seen[0].abs_diff(200) <= 12 && half_seen[1].abs_diff(40) <= 12 && half_seen[2].abs_diff(90) <= 12, "{half_seen:?}");
        assert_eq!(frames[1].buffer().get_pixel(8, 8)[3], 255);
    }

    #[test]
    fn garbage_is_an_invalid_image() {
        let result = process(b"this is not an image at all, not even close", &options());
        assert!(matches!(result, Err(Failure::InvalidImage(_))));
    }

    #[test]
    fn a_format_that_is_not_accepted_is_an_invalid_image() {
        // A BMP header: recognised by its first bytes, and not one of the four.
        let result = process(b"BM\x46\x00\x00\x00\x00\x00\x00\x00\x36\x00\x00\x00\x28\x00\x00\x00", &options());
        assert!(matches!(result, Err(Failure::InvalidImage(_))));
    }

    #[test]
    fn a_cut_off_image_is_an_invalid_image() {
        let png = encode(&gradient(80, 80), ImageFormat::Png);
        let result = process(&png[..png.len() / 2], &options());
        assert!(matches!(result, Err(Failure::InvalidImage(_))));
    }

    #[test]
    fn too_many_pixels_are_refused() {
        let result = process(&encode(&gradient(300, 10), ImageFormat::Png), &options());
        assert!(matches!(result, Err(Failure::DimensionsTooLarge(_))));
    }

    #[test]
    fn too_many_bytes_are_refused() {
        let options = Options { max_input_bytes: 16, ..options() };
        let result = process(&encode(&gradient(80, 80), ImageFormat::Png), &options);
        assert!(matches!(result, Err(Failure::InputTooLarge)));
    }

    #[test]
    fn arguments_are_parsed() {
        let args = ["--size", "128", "--animated-size", "64", "--max-dimension", "2048", "--max-input-bytes", "1000"].map(String::from);
        let options = parse_args(args.into_iter()).unwrap();
        assert_eq!((options.size, options.animated_size, options.max_dimension, options.max_input_bytes), (128, 64, 2048, 1000));

        assert!(parse_args(["--size".to_owned()].into_iter()).is_err());
        assert!(parse_args(["--size", "0"].map(String::from).into_iter()).is_err());
        assert!(parse_args(["--nope", "1"].map(String::from).into_iter()).is_err());
    }
}
