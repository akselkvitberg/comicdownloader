module comicdownloader.ImageDecoder

open System.IO
open SkiaSharp

let private openCodec (bytes: byte array) =
    use data = SKData.CreateCopy(bytes)

    match SKCodec.Create(data) with
    | null -> raise (InvalidDataException("The image format was not recognised"))
    | codec -> codec

// Reads the dimensions from the header without decoding the pixels.
let readSize (bytes: byte array) =
    use codec = openCodec bytes
    codec.Info.Size

// Decodes to tightly packed, unpremultiplied RGBA. SKBitmap.Decode would accept a
// truncated download, so go through the codec and require a complete image.
let decode (bytes: byte array) =
    use codec = openCodec bytes
    let info = SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul)
    let bitmap = new SKBitmap(info)

    match codec.GetPixels(info, bitmap.GetPixels()) with
    | SKCodecResult.Success -> bitmap
    | result ->
        bitmap.Dispose()
        raise (InvalidDataException($"The image could not be decoded: {result}"))
