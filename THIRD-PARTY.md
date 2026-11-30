# Third-party notices

Spektrafilm for Capture One is an independent project for a separately installed copy of Capture One. The title identifies the upstream film emulation engine and the host application. Trademark rights are outside the scope of the code and data licenses below.

## Windows distribution status

Windows downloads are paused. Two local inputs still contribute to the renderer. The Schott KG3 curve sets the enlarger light used by all eight print stocks. The Hanatos spectral array supplies the Hanatos 2025 and 2026 reconstruction modes. The renderer includes values calculated from KG3 and uses a converted copy of the Hanatos array at runtime. Redistribution terms for those inputs are still under review. Historical release tags include the original data. [Windows release status](https://github.com/nothing-complex/spektrafilm-for-capture-one/releases/tag/v1.0.0)

For a local build, supply a copy of the two inputs you have permission to use. Run `python .\Import-SpectralInputs.py "D:\path\to\data"` with the `src/spektrafilm/data` folder of the reference source or the `Resources/data` folder of the OFX source at the revisions below. The importer checks both digests before restoring them locally. [Files and SHA-256 digests](qa/local-spectral-inputs.json)

The 1.0 ZIP also contained twelve optical curves and a spectral coefficient file that the integration can omit. These included the Canon 24 mm lens curve, which the build used to read even though none of the 28 stock profiles selects that lens model.

Capture One users supply a licensed copy of a supported Windows host. The integration uses a custom renderer built from the OFX source. It does not load an installed official OFX plug-in or require a separate purchase of the spektrafilm engine.

## Launcher artwork and corresponding source

The launcher, original icon, and icon export script are distributed under the repository's GPLv3 license. The icon was developed with ImageGen. It uses two sweeping leaves with three film perforations. Capture One is named to identify the host application.

Development packages carry their exact corresponding source in Source.zip. Tagged release packages identify their matching public source tag in SOURCE.txt. The source contains the project build scripts and the notices for separately licensed resources.

## spektrafilm OFX

The Vulkan renderer is built from Aedan Diez’s public spektrafilm OFX source at commit `86476afc5b077de77e2278e3658d1ba9309892a1`, with the changes recorded in [UPSTREAM-CHANGES.md](UPSTREAM-CHANGES.md). The [OFX source license](upstream-ofx/LICENSE.txt) is GNU GPL version 3. The 1.0 renderer, shaders and tables were built from the tagged source and its inputs. See the measurement review above. The bundled OFX stock files retain their individual credits and license notices. See the [OFX source](https://github.com/chaert-s/spektrafilm-ofx/tree/86476afc5b077de77e2278e3658d1ba9309892a1) and [upstream third-party notices](upstream-ofx/Legal/THIRD_PARTY_NOTICES.txt).

The upstream [official binary notice](upstream-ofx/Legal/SPEKTRAFILM_OFX_LICENSE.txt) and [OFX-exported LUT license](upstream-ofx/Legal/SPEKTRAFILM_OFX_LUT_LICENSE.txt) are kept for reference. They cover upstream official packages and their exported LUTs. Spektrafilm for Capture One builds its own renderer. The package omits the official OFX bundles, their presets, and the licensed SMPTE ST 2065-2 data required by Academy Printer Density.

The spectral reconstruction includes Johannes Hanika’s Hanatos 2025 work and an alternate reconstruction based on Mallett and Yuksel’s 2019 paper. The upstream notices link to the original work. [vkdt](https://github.com/hanatos/vkdt) · [Mallett and Yuksel](https://diglib.eg.org/items/bbffa865-e99c-4c1f-bd33-70102dc8af78)

## spektrafilm Python reference

The optional LUT worker uses the GPLv3 Python reference implementation by Andrea Volpato at commit `3bb2c2d2801ff68b92019cf1dbcbb133d60832bc`. The upstream [source license](upstream-spektrafilm/LICENSE), [citation metadata](upstream-spektrafilm/CITATION.cff), and [profile and LUT license](upstream-spektrafilm/SPEKTRAFILM_LICENSE.txt) accompany it. Its film profile JSONs and direct derivatives, including `.cube` files from the native Vulkan and optional Python LUT exporters, carry CC BY-SA 4.0 attribution to Andrea Volpato. If you share an exported LUT, retain its attribution, source and license links, and indicate changes. [spektrafilm reference source](https://github.com/andreavolpato/spektrafilm/tree/3bb2c2d2801ff68b92019cf1dbcbb133d60832bc) · [CC BY-SA 4.0](https://creativecommons.org/licenses/by-sa/4.0/)

## External dependencies

Builds use a locally installed Vulkan SDK and Visual Studio C++ toolchain. The panel builds against managed assemblies in the user’s Capture One installation. The distribution excludes those assemblies, Capture One SDK files, and Capture One camera ICC templates. The renderer uses the Vulkan loader supplied by the installed graphics drivers. The optional Python setup obtains Python packages from their package index. Those packages retain their own licenses and notices. No Python wheels, LLVM tools, standalone Vulkan SDK files, or Capture One components are redistributed here.
