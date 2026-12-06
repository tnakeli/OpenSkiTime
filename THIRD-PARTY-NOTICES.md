# Third-Party Notices

OpenSkiTime uses the following third-party software components.

## QuestPDF

Project: QuestPDF\
Purpose: PDF document generation\
License: QuestPDF Community License\
Website: https://www.questpdf.com/

OpenSkiTime is an MIT-licensed open-source project and uses QuestPDF
under the terms of the QuestPDF Community License.

## mikradio

Project: mikradio (AI motorsport radio)\
Purpose: design reference for the optional race radio\
Source: https://github.com/lassiniemisto/mikradio (reviewed at commit 7c0ed0e)\
Author: GitHub user lassiniemisto

The race radio (`src/OpenSkiTime.LiveTiming.Radio`) is a C# reimplementation inspired by mikradio's pipeline: priority event
batching, multi-host dialogue as JSON lines with interruptible markers, a style-only curation pass, a producer agent with a
phase gate, and topic/style memories and an event diary. The dialogue, curation and producer prompts in `RadioPrompts.cs`
adapt the structure and several rules of mikradio's prompts. The repository has no license file; its author permitted the
OpenSkiTime project to use its ideas and code. No voice IDs, team data, articles or names were copied.

## Twemoji Country Flags font

Project: country-flag-emoji-polyfill 0.1.10 by TalkJS (https://github.com/talkjs/country-flag-emoji-polyfill)\
Purpose: draws country flags on the live timing page where the system has no flag emoji (Windows)\
File: `src/OpenSkiTime.LiveTiming.Server/wwwroot/fonts/TwemojiCountryFlags.woff2`
(SHA-256 `9f04f14429bb6a9f415c7a4dd902a918d7e81a4f7526c415496fdb063954e3b8`)\
License: font code MIT (Copyright (c) 2022 TalkJS); flag graphics from Twemoji
(https://github.com/twitter/twemoji), Copyright Twitter, Inc. and other contributors, licensed under
CC-BY 4.0 (https://creativecommons.org/licenses/by/4.0/).

The font file is redistributed unchanged.

## Twemoji flag pictures in the desktop application and PDF reports

Project: Twemoji (jdecked/twemoji 15.1.0, https://github.com/jdecked/twemoji), the maintained fork of
https://github.com/twitter/twemojiPurpose: the flag shown before the nation code in desktop views and PDF reports, as on the live timing pageFiles: `src/OpenSkiTime.Application/Flags/*.png`, one small PNG per country, rendered from the Twemoji SVG flags and
cropped to the flag. They are embedded in the application and used by `NationFlags`.License: Copyright Twitter, Inc. and other contributors, graphics licensed under CC-BY 4.0
(https://creativecommons.org/licenses/by/4.0/). The pictures are scaled and cropped; no other change.

## Offline receipt recognition

Project: PaddleOCR PP-OCRv4 text recognition model (https://github.com/PaddlePaddle/PaddleOCR), ONNX conversion by
RapidOCR (https://github.com/RapidAI/RapidOCR)\
Purpose: reads printed timing receipts locally\
License: Apache License 2.0; the model file is downloaded at build time from a pinned revision, verified by SHA-256
and redistributed unchanged.

The model runs on ONNX Runtime (Microsoft, MIT License) and the receipt layout is analysed with OpenCvSharp and OpenCV
(Apache License 2.0). The native OpenCV library includes libjpeg-turbo, libpng, zlib, libtiff, libwebp, OpenJPEG and
OpenEXR under their own permissive licenses, and Intel IPP for OpenCV, redistributed in binary form under the Intel
Simplified Software License. Sources, revisions and license texts are listed in
`src/OpenSkiTime.Recognition/Licenses/Recognition-Sources.txt` and installed under `licenses/recognition`.

## Other dependencies

Additional third-party dependencies are managed through NuGet.
Their respective licenses remain applicable to those components.
