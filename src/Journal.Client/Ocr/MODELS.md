# Local OCR data and notices

These are public language models, not user documents. No download happens at runtime.

The shipped engine is RapidOcrNet 4.2.0 (Apache-2.0), using PP-OCRv5 Cyrillic
models (PaddleOCR / RapidAI, Apache-2.0). No Latin-only default models are copied.
The application passes explicit local paths to `InitModels` and never downloads models.

`rapid/det.onnx` and `rapid/cls.onnx` are unmodified public model bytes from the
RapidOcrNet 4.2.0 NuGet package. Their SHA-256 hashes match RapidAI's model list:
https://github.com/RapidAI/RapidOCR/blob/main/python/rapidocr/default_models.yaml

`rapid/rec.onnx` is from the versioned RapidAI model URL:
https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv5/rec/cyrillic_PP-OCRv5_rec_mobile.onnx

`rapid/keys.txt` is the matching PP-OCRv5 Cyrillic dictionary from:
https://github.com/PaddlePaddle/PaddleOCR/blob/main/ppocr/utils/dict/ppocrv5_cyrillic_dict.txt

The model/dictionary bytes total 13,914,957 bytes.

SHA-256:

```
rapid/det.onnx 4d97c44a20d30a81aad087d6a396b08f786c4635742afc391f6621f5c6ae78ae
rapid/cls.onnx 54379ae5174d026780215fc748a7f31910dee36818e63d49e17dc598ecc82df7
rapid/rec.onnx 90f761b4bfcce0c8c561c0cb5c887b0971d3ec01c32164bdf7374a35b0982711
rapid/keys.txt db40aa52ceb112055be80c694afdf655d5d2c4f7873704524cc16a447ca913ba
```

`rapid/licenses/` contains the full Apache-2.0 license, the unmodified RapidOcrNet
README with its upstream notices, ONNX Runtime MIT license + third-party notices,
SkiaSharp MIT license + native third-party notices, and Clipper2 BSL-1.0 license.
RapidOcrNet source (package commit):
https://github.com/BobLd/RapidOcrNet/tree/708cae2fcb88720e1d891a81b5ee3e8b2bcc139e

PdfPig 0.1.16 (Apache-2.0): see `LICENSE-PdfPig.txt` and `NOTICES-PdfPig.txt`.
https://github.com/UglyToad/PdfPig/tree/a7bb35662bbbf405efddad50aedc9bcdcf515afc

TesseractOCR 5.5.2 was evaluated externally but is NOT a project dependency or
part of the publish output: its bundled Leptonica binary contains old image
codecs (libtiff 4.3.0, libjpeg-turbo 2.0.6). The public `tessdata/*.traineddata`
and related license texts left in this source directory are comparison leftovers,
not used or copied by the project; files were not deleted under the user's instruction.
Their origin is tessdata_fast commit 87416418657359cb625c412a48b6e1d6d41c29bd;
SHA-256 eng: 7d4322bd2a7749724879683fc3912cb542f19906c83bcc1a52132556427170b2;
rus: e16e5e036cce1d9ec2b00063cf8b54472625b9e14d893a169e2b0dedeb4df225.

Keep `rapid/`, this file and PdfPig notices in published output. The Windows PDF
renderer is an OS component, not a redistributed PDFium/Ghostscript binary.
