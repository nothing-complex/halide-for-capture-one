# Spektrafilm for Capture One

Film simulation and stock profiles by [Andrea Volpato](https://github.com/andreavolpato/spektrafilm). GPU port by [Aedan Diez](https://github.com/chaert-s/spektrafilm-ofx). Independent Capture One integration by Luka Kauzlaric.

**Windows downloads are paused** while we verify redistribution terms for optical measurements and the renderer tables derived from them. Historical release tags still include those inputs. [Read the release notice](https://github.com/nothing-complex/spektrafilm-for-capture-one/releases/tag/v1.0.0).

<p align="center"><strong>Help fund a current Capture One perpetual licence</strong></p>

<p align="center">I develop the Capture One integration on an older version of Capture One. A monthly subscription is outside my budget, and I need ongoing access to the current version to keep testing and shipping compatibility updates. If Spektrafilm is useful in your work, donations go towards that licence.</p>

<p align="center"><strong><a href="https://ko-fi.com/lukakauzlaric">Contribute to the licence fund on Ko-fi</a></strong></p>

<img src="assets/Spektrafilm.png" width="96" alt="Two sweeping blue and violet leaves with three film perforations" />

An independent Windows tool that brings the spektrafilm film and print simulation into Capture One. Develop your RAW in Capture One, adjust the film look in a docked or floating panel, and export the result as a 16-bit image.

**Version 1.0** includes independent Film, Diffuse and Lens controls, a live Viewer that follows Capture One’s monitor profile, and 16-bit delivery through Capture One’s Export dialog.

The integration requires your own licensed Capture One installation and a Vulkan-capable GPU. It uses its own build of Aedan’s renderer. You don’t need to buy spektrafilm or install the official OFX plug-in. Version 1.0 was tested on these two Windows builds.

| Capture One build | What to expect |
| --- | --- |
| **16.9.1.3943** | Verified the calibrated live Viewer and native 16-bit TIFF export with Lens active on an edited Fujifilm RAW. |
| **16.4.6.2414** | The panel loads and neutral Lens passes through to Capture One. **Active Lens can make both the Viewer and exported TIFF substantially darker** on an edited Fujifilm RAW. Keep Lens off on this build when colour matching matters. |

Capture One provides older installers in your account when your license supports them. [Capture One download guide](https://support.captureone.com/hc/en-us/articles/14996282988957-Download-an-Older-Version-of-Capture-One)

With both versions installed, choose **Capture One version** in the launcher's left sidebar. Each version has its own recent projects and pins. **Open a copy of your catalog for the 16.9 trial** so you can return to the 16.4 original after the trial. Capture One upgrades older catalog databases when opening them in 16.9. [Capture One 16.9.1 release notes](https://support.captureone.com/hc/en-us/articles/40617282859677-Capture-One-16-9-1-release-notes)

## Open a previously downloaded copy

1. If you already have the Windows x64 ZIP, extract it to a local folder.
2. Run **Install Spektrafilm for Capture One.cmd**. It installs under your Windows account and creates the **Spektrafilm for Capture One** desktop shortcut. A fresh install uses `%LOCALAPPDATA%\Programs\Spektrafilm for Capture One`.
3. Close Capture One. Use the new shortcut and select a catalog, or choose **Browse** to add an existing `.cocatalogdb` file. Select **Open with Spektrafilm**. The launcher backs up the closed database before opening it.
4. Select a photo and open the **Spektrafilm for Capture One** tab with the Spektrafilm icon. Allow the Viewer to develop the first frame.

For portable use, open **LaunchSpektrafilm.vbs** from the extracted folder. The launcher and desktop shortcut open without a console. The command file is also available for terminal arguments and diagnostics.

**Recent catalogs** and **Recent Sessions** come from Capture One's recent documents and the launcher's own history. Use **Pin** to keep a project in **Pinned**, or search by name or path. **Remove from list** hides a project and preserves its files and saved look. Use **Browse** to add it again. Catalogs open with Spektrafilm and its pre-launch backup. Sessions open with Capture One's native tools.

### Try the multi-catalog preview

List the catalogs you want to use when you launch from PowerShell. Spektrafilm verifies a separate catalog and saved-look backup for each listed file before Capture One opens.

```powershell
.\Start-Spektrafilm.ps1 -CatalogPath 'D:\Catalogs\A.cocatalogdb' -AdditionalCatalogPath 'D:\Catalogs\B.cocatalogdb'
```

Enable **Open in new window** in Capture One’s General preferences, then use **File → Open** for the additional catalog. Spektrafilm follows the active approved window and keeps its looks and export jobs keyed to that catalog. Grouped launches keep copied catalogs’ saved looks independent. To move looks between catalogs, run the saved-look restore for the intended destination separately. [Capture One’s guide to opening multiple catalogs](https://support.captureone.com/hc/en-us/articles/360002649858-How-do-I-open-more-than-one-Catalog-or-Session-at-a-time)

Closing one window while two exact copies of a catalog are open remains under audit.

To update, close Capture One and run the new release's installer. The installer updates the existing installation in place, replaces its desktop shortcut, and retains saved looks and the optional Python environment. If you retained the original checksum file, compare it with `Get-FileHash -Algorithm SHA256` on your ZIP.

Updates also preserve custom files inside bundled folders. If a new package conflicts with a customized file or folder, its previous contents are retained under **Recovered files** inside the installation. The installer prints that location. New packages carry build and file manifests; mismatched runtime files are rejected before installation or launch.

If an update is interrupted, run the installer again. It can restore the verified prior installation and reports where it kept the interrupted copy. A completed update also keeps the prior version until a launch confirms that the Spektrafilm panel and native Export are ready. If any custom file in the prior version differs from its migrated copy, the prior folder stays available at the path printed by the installer.

The preset dialogs open in `%LOCALAPPDATA%\FilmToolsForCaptureOne\Presets` by default. You can choose another location, including a preset kept in an earlier installation.

## Tangent Element controls with Nudge

Grade in Resolve as well? Nudge’s public Windows beta puts Resolve controls on your Tangent Element panels. A separate Capture One bridge is in development so the same hardware can follow you from Capture One’s own tools into the Spektrafilm tab. Spektrafilm also works on its own with a mouse and keyboard. [Explore Nudge](https://github.com/nothing-complex/nudge)

The development bridge compiled and passed launcher preflight on **16.4.6.2414** and **16.9.1.3943**. Isolated tests covered docked and floating tool routing and recalling the selected control bank. Live hardware input, OLED feedback and Undo with Spektrafilm 1.0 still need verification. The bridge targets the four USB Tangent Element modules.

## Use the panel

- Turn **Enable Spektrafilm** on or off. The live look follows the selected photo and stays visible when you switch tool tabs. **Show source** temporarily displays the developed source for comparison.
- **Enable Spektrafilm Diffuse** and **Enable Spektrafilm Lens** work independently of film and of each other. They start off on new photos. Expand their sections under **Spektrafilm optics** to adjust the diffusion filter, distortion, corner darkening, or lateral chromatic aberration. With Film and Diffuse both on, the standalone filter takes the place of Film’s Camera diffusion settings. All three switches and their values are saved per variant and follow **Copy Look** and **Apply Look**.
- With Diffuse or Lens on its own, **Color management** is automatic. Capture One uses the source’s camera or embedded profile to develop into a verified Linear Rec.2020 working space. The Viewer handles display colour and native Export uses the recipe’s ICC profile. Turn on **Override optics color management** to save a working space and render output encoding for that variant. When Film is on, the effects share Film’s input and output settings.
- With Film off, Lens starts neutral. Move **Radial distortion**, **Corner darkening** or **Lateral chromatic aberration** to apply it. For diffusion, adjust the filter inside **Spektrafilm Diffuse**. Zeroing the last active adjustment or switching the last effect off returns control to Capture One. Your settings stay available for the next edit.
- **Capture One 16.4.6** has a known active-optics colour discrepancy. On a Fujifilm RAW, an active vignette darkened the centre by roughly four RGB levels on a 0–255 scale. Neutral Lens exported pixel-identically in both tested versions. The same active-vignette test on **16.9.1** stayed within one level at the centre.
- **Save effect keywords** adds Capture One keywords for the selected photo’s active effects. The tags are for search and organization. Changing a switch changes the saved look, and existing keywords stay on the photo.
- Choose **Window → Viewer** to see the live preview in Capture One’s separate Viewer. When both windows show the same selected photo and there is room for a second display surface, they share one film frame. The separate window controls Auto quality and shows zoomed drag previews. [Capture One Viewer window](https://support.captureone.com/hc/en-us/articles/360002474418-Full-Screen-mode)
- In Capture One’s **Before/After → Split View Slider**, the left side shows Capture One’s Before image with composition changes applied. The right side shows the current edits and live Spektrafilm look. **Full View** shows Capture One’s Before image across the Viewer. [Capture One Before/After guide](https://support.captureone.com/hc/en-us/articles/360008828758-Comparing-images-with-the-Before-After-feature)
- Select **Print Simulation** to pair a negative and print stock, or **Scan Film** to work from film alone. Use film exposure, print exposure and look strength to set the overall result. Double-click a slider to restore its default. The number fields accept direct entry.
- In a number field, use the arrow keys for small adjustments. Holding an arrow key saves each step and groups the changes into one Capture One Undo action. Press **Alt+Home** to discard unfinished typing and reset just that slider. Mouse-wheel adjustments follow Capture One’s Tool Tabs preference. With wheel adjustments enabled, Alt lets you scroll the tool instead. [Capture One slider controls](https://support.captureone.com/hc/en-us/articles/360002484318-Adjustments-controls-Sliders) · [Mouse-wheel preference](https://support.captureone.com/hc/en-us/articles/360004339077-Using-the-mouse-scroll-to-change-a-slider-s-value)
- Type the start of a stock name in its picker. Use the picker’s context menu to add or remove the selected stock from favourites. **Recent presets** lists the latest saved or applied preset files.
- Expand the development, print, spectral reconstruction and optics sections for push/pull, dye and filter adjustments, halation, diffusion, scanner effects and grain. Choose **Hanatos 2026** in **Spectral reconstruction and DIR** to use the newer reconstruction. Hanatos 2025 remains the default. The **Capture One Grain** section shows the photo’s current native grain above the staged settings. **Apply grain** sends the staged values to Capture One. **Restore grain** is available while the active receipt still matches. It works after restart and with Spektrafilm switched off. If Spektrafilm observes a native grain edit, Restore stays disabled even if the numbers return to their previous values. Applying different grain settings starts a new restore point.
- When an optical or film-development stage is bypassed, its disabled controls explain how to turn it back on. This includes preflash colour and DIR inhibition and diffusion. Their values stay in the saved look and return when you re-enable the stage.
- In **Scanning**, enable **Preserve radius at high resolution** to keep a wide Unsharp radius closer to its micrometer setting on high-resolution renders. The option is saved with the look and applies to Viewer and export rendering.
- In **Coupler diffusion**, enable **Preserve diffusion widths at high resolution** to maintain the physical scale of wide DIR core and tail effects. This option is off by default. The Viewer and native Export use the setting saved with the look.
- Use Capture One’s Undo and Redo for film changes. A slider drag is one history entry, with each movement saved as it happens.
- The inspector chevron hides or shows the controls while the live look stays on. Choose **Float Tool** in the tool’s three-dot menu. Spektrafilm remembers each workspace’s floating position, size and scroll. Choose **Dock Tool** to return to the expanded Spektrafilm tab, or close the floating window to return the tool to the inspector.
- Use **Viewer resolution** to select native size, a manual 720–4096 px long-edge cap, or **Auto (up to 4096 px)** based on the current Viewer size, zoom and available system memory. If a render runs out of memory, Auto tries once at a lower resolution and shows the resulting size. Switch to another resolution and back to Auto to try the higher tier again on the same photo. **Drag preview resolution** sets the temporary long edge while adjusting sliders. 1200 px is the starting value. Set it to 1600 or 2048 px for more detail, or lower either setting to reduce GPU work. The Viewer returns to its selected quality when the drag settles.
- In a two- to four-photo Viewer, Spektrafilm renders the other visible photos with their own looks after the active photo settles. New comparison previews use up to 1600 px on the long edge, or less when memory is tight. Select any of the photos to edit it at your chosen Viewer resolution.
- In the color controls, pick the input working space Capture One develops into. Use sRGB to start, or choose Linear Rec.2020, ProPhoto RGB or Adobe RGB (1998). Capture One applies RAW development, its camera profile and the selected film curve before Spektrafilm receives the image. Linear Rec.2020 sets the transfer and primaries of that developed image. The Viewer supports sRGB, Rec.709 gamma 2.4 and Linear Rec.709. Native recipe exports use the selected supported RGB ICC profile.
- The live Viewer uses the monitor profile Capture One assigns to that Viewer window. **Viewer histogram**, pixel readings and saved preview PNGs use sRGB. Move over the Viewer for a pixel reading, or select **Mark clipped channels** to highlight pixels with a channel at 255. **Show source** switches all three tools to the source preview.
- Crop handles and annotations draw above the film preview. Capture One’s Focus Mask, Exposure Warning and visible layer masks temporarily display its own image. Turn them off to return to the film preview. Capture One’s histogram and colour readouts measure its own image.
- Untouched variants start with Spektrafilm off. Turn on **Enable Spektrafilm** to begin. Turning it off keeps the existing look.
- Choose **Copy Look** or press **Ctrl+Alt+C** on a photo with a look. Capture One’s **Ctrl+Shift+C** also captures that photo’s saved Spektrafilm look during the current session. Select one or more destinations and choose **Apply Look** or press **Ctrl+Alt+V**. One Undo reverts the applied look. Capture One’s **Ctrl+Shift+V** applies its normal native adjustments.
- Use **Save preset** and **Load preset** in **Presets and LUT export** to retain the film look, optics, enable switch and staged grain values. Loading a preset leaves the actual Capture One Grain adjustment untouched. In **Select settings to copy or load**, choose the sections you want, click **Copy selected settings**, then select a destination photo and click **Apply copied settings**. The selected sections are available after reopening Capture One or opening another catalog with Spektrafilm on the same Windows profile. The next Spektrafilm Copy replaces them.
- To paste those sections to several variants, select them in Capture One and choose **Apply to selected variants…**. The confirmation shows how many variants will be affected. **Stop applying copied settings** keeps the changes already saved. One Capture One Undo reverts the saved group. The command accepts up to 1,000 variants.
- If Capture One closes during a batch, reopen the panel to see how many looks were saved. Copy the source settings again before applying them to the outstanding variants.
- Capture One’s **Clone Variant** carries each saved Spektrafilm look to its matching clone, including when several variants share the same RAW. **New Variant** starts with fresh defaults. If a clone can’t be matched safely, the panel prompts you to use **Copy selected settings** and **Apply copied settings**.

Each Spektrafilm launch writes a status file under `%LOCALAPPDATA%/FilmToolsForCaptureOne/Launch status`. It records whether the panel is ready, whether native Export connected, and whether the Viewer is disabled, waiting, rendering, showing an image or reporting a processing error. For diagnosis from PowerShell, run `Start-Spektrafilm.ps1 -CatalogPath <database> -WaitForPanel`. A slow startup remains open if the readiness wait expires.

If the shortcut reports that Capture One is already running, use the open window or close Capture One and reopen it through the shortcut. If Spektrafilm is still preparing a launch, give it time to finish the catalog backup.

The PowerShell and portable launchers keep the workspace’s selected tab. Add `-ShowTool` to open the Spektrafilm tab immediately. The desktop shortcut opens that tab for you.

Move the Spektrafilm tab using Capture One’s tab controls. Spektrafilm remembers its position in the active workspace and restores it the next time you open that workspace through the launcher.

Capture One’s **Remove Tool Tab** command hides the Spektrafilm tab for that workspace. The live look and native Export still use your saved edits. Choose **Window → Show Spektrafilm Tool** to bring the tab back while Capture One is open. The Spektrafilm desktop shortcut and `-ShowTool` also open the tab on launch.

## Saved looks

Spektrafilm automatically saves every change to the selected Capture One variant, including the enable switch, stocks and sliders. Preview resolution, comparison and panel layout are separate from the look. Each change is committed immediately, so Capture One can reopen the last complete save after a crash. Choose the same catalog through the desktop shortcut to restore its saved looks. If Capture One cannot save a change to either location, stay open when prompted and restore access to storage so Spektrafilm can retry.

Saved looks are associated with the catalog's path on this computer. The launcher backs up the current saved looks with the catalog. For a manual backup, close Capture One and copy `Variant looks`, `Look generations` and `Look recovery` from `%LOCALAPPDATA%\FilmToolsForCaptureOne` along with your catalog. Use **Save preset** to take a look to another catalog or computer.

If an older journal entry is damaged and the latest entry still verifies, the panel shows the latest saved look with editing paused. Choose **Restore latest saved look** to resume editing. Spektrafilm preserves the damaged journal in `Look recovery`.

If a pending slider edit conflicts with a look saved outside the panel, you can review the pending settings and choose **Restore pending edit**. Spektrafilm archives both versions before saving your choice.

## Export at 16 bits

With Spektrafilm enabled, select the photo and one enabled Export Recipe, then open Capture One's **Export** dialog and click **Export**. The exported file contains the film look and the enabled optical effects. For a supported single-photo recipe with a resolved filename and existing destination folder, both **Export** and **Export with Previous Settings** write directly to the recipe destination. The recipe supplies the size, crop, print resolution and local RGB ICC profile. Spektrafilm can deliver **16-bit TIFF**, **16-bit PNG**, **16-bit PSD** and **16-bit PSB**. TIFF delivery from a TIFF recipe inherits its lossless compression setting (Uncompressed, LZW or ZIP). Spektrafilm converts its SDR film output to the destination profile at 16 bits and embeds the exact profile. Choose an RGB profile for this workflow. A recipe with no profile path uses sRGB. [Capture One recipe formats](https://support.captureone.com/hc/en-us/articles/360002646678-Specifying-file-format-in-the-Process-Recipe-tool)

Choose **PSB** for a layered Photoshop document that would exceed the PSD 2 GB limit. A PSD recipe that may exceed the limit opens Save and offers PSB. PSD and PSB retain the same editable overlays, crop path and guides when available. [Capture One PSB support](https://support.captureone.com/hc/en-us/articles/31348568482077-PSB-format-support)

The recipe’s **Disable All** setting suppresses Capture One sharpening during RAW development before Spektrafilm applies the look. Recipes stored in Capture One’s lens-only mode retain lens sharpening and suppress the Sharpening tool’s adjustments. Screen and Print output sharpening are disclosed as omissions. [Capture One crop and sharpening options](https://support.captureone.com/hc/en-us/articles/360020904857-Adjustments-tool)

Text and image watermarks from the selected recipe are applied after the film look and delivery profile conversion. Capture One supplies the rendered mark, its position and its opacity. PSD stores a visible mark as an editable **Watermark** layer above the film image, with both shown in the merged preview. TIFF and PNG include the watermark in the image pixels. [Capture One watermark export](https://support.captureone.com/hc/en-us/articles/360007504778-Where-is-the-watermark-on-the-exported-image)

When the recipe includes **Annotations**, Capture One's rendered strokes appear on a separate pixel layer above the film and watermark in PSD. TIFF and PNG include the strokes in their pixels. [Capture One annotation export](https://support.captureone.com/hc/en-us/articles/360002637598-Processing-images-with-annotations)

When the recipe includes **Overlay**, Spektrafilm uses the image loaded in Capture One’s Overlay tool at its chosen position, scale and opacity. PSD keeps it on an editable **Overlay** layer. TIFF and PNG include it in the exported pixels. [Capture One export recipes](https://support.captureone.com/hc/en-us/articles/360002633697-Process-Recipes-and-Export-Recipes)

If the recipe asks for JPEG, 8-bit TIFF or 8-bit PSD, or another unsupported format, the Save title names the request and offers 16-bit alternatives. Export history records the actual file format when it differs from the recipe. **Crop to Path** preserves the full image and adds an editable **Crop** path to the PSD. Where Capture One enables advanced guides, its **Guides** recipe setting adds editable guides inside the delivered canvas. Save and export history disclose unavailable watermarks, transparency overlays or annotations, Screen or Print sharpening, and paths or guides omitted from alternate formats. [Capture One crop settings](https://support.captureone.com/hc/en-us/articles/360020904857-Adjustments-tool) · [Capture One guide export](https://support.captureone.com/hc/en-us/articles/360002676098-Exporting-Guides-in-Capture-One-Enterprise)

On hosts with **Include Content Credentials**, a recipe with that switch on stops the Spektrafilm export before rendering. Turn off the recipe switch to export the film look, or turn off Spektrafilm on the selected images to let Capture One sign its own export. [Capture One Content Credentials](https://support.captureone.com/hc/en-us/articles/21230910200477-Content-Credentials-All-in-One-Studio)

Newer Capture One versions can include adjustment masks as individual alpha channels in PSD and PSB files. The Spektrafilm compatibility builds ask you to approve omitting those channels when saving a single recipe. A multi-recipe export identifies the recipe that requests them. If you need editable mask channels, switch off Spektrafilm for that export and use the native Photoshop recipe. [Capture One mask channel export](https://support.captureone.com/hc/en-us/articles/32398712990237-Export-masks-from-Capture-One-to-Photoshop)

For a single photo, Spektrafilm uses the selected recipe’s Capture One naming preview. If the recipe includes a counter, saving the suggested filename advances it by the increment you set in Capture One. Canceling, a failed write, or using a different filename leaves the counter alone. If the counter changes while the export is running, Spektrafilm keeps the approved file and reports that the naming changed. [Capture One Naming tool](https://support.captureone.com/hc/en-us/articles/360020905117-Naming-tool) · [Controlling the counter](https://support.captureone.com/hc/en-us/articles/360002533438-Controlling-the-counter)

**Add Suffix** uses the first available numbered filename. **Skip** preserves an existing file when a supported TIFF, PNG, PSD or PSB recipe resolves to that exact path. For one photo with a supported recipe set to **Overwrite**, the native Export command replaces the file at the resolved destination after checking its identity. Windows Save handles unresolved destinations, substitutions and explicit selection of a redirected overwrite destination. It opens in the resolved recipe folder or at the existing recipe root if the subfolder is missing. [Capture One Export Recipes](https://support.captureone.com/hc/en-us/articles/360021057158-Export-Recipes) · [Location tool](https://support.captureone.com/hc/en-us/articles/360020905077-Location-tool)

Spektrafilm reads **Job Name** and **Subfolder** from Capture One’s Cross Recipe Tokens tool when a recipe uses those tokens. A filename counter included through Job Name follows the recipe counter. [Capture One Cross Recipe Tokens](https://support.captureone.com/hc/en-us/articles/4406101439633-Cross-Recipe-Tokens-tool)

Native recipe exports include the permitted copyright and rating when available. **All Other Metadata** includes the creator and their job title, image title, headline, description, caption writer, credit line, source, job identifier and instructions. **Camera Data** includes the capture date, camera make and model, lens, shutter speed, aperture, focal length, exposure compensation and ISO when Capture One supplies them. The **All**, **None** and **From selected keyword libraries** settings control flat and hierarchical keywords. These fields are embedded as XMP. GPS and device serial numbers are omitted. **Save preview PNG** saves the on-screen comparison frame. [IPTC Photo Metadata Standard](https://www.iptc.org/std/photometadata/specification/IPTC-PhotoMetadata-2025.1.html) · [Adobe EXIF fields in XMP](https://developer.adobe.com/xmp/docs/xmp-namespaces/exif/)

Once you choose a destination, the panel reports Capture One development, film rendering and saving. When another render is using the available GPU memory, the panel shows **Waiting for GPU rendering capacity**. You can cancel the export while it waits. The Viewer also shows this message if a slider edit is waiting, then displays the latest edit when the GPU becomes available. Closing the Export dialog or switching workspaces leaves the job running in the same open catalog. The rebuilt Spektrafilm tool shows progress and offers **Cancel export**. Closing the catalog cancels its active job. If a write fails while Capture One's Export dialog is still open, the dialog title reports the failure and you can choose a fresh destination. When both the dialog and tool are hidden, Spektrafilm reports the failure through Capture One's Windows notifications.

After a restart, **Check interrupted export** can confirm that the finished file was already saved. Spektrafilm checks the checksum and the file's identity when Windows supplies one, then updates the original job. To render again, select the image and choose **Retry interrupted export** when available. Spektrafilm verifies the original, adjustments, camera profiles, film settings, recipe and rendering files, then opens Save at the previous destination in the same format. It checks the Capture One adjustments and camera profiles again after Save and during RAW development. Use a new export if you changed the look, recipe or build, or if the interruption happened before the retry information was saved.

The check can remove a temporary file left by a stopped export when Windows verifies that it still belongs to that job. For a finished numbered export, **Check interrupted export** shows any forward **Output Counter** update for approval. Enable the original recipe with its original naming template before approving. Capture One keeps its current increment and any counter value that has already passed the exported number.

To export several images, select them in Capture One and use **Export** or **Export with Previous Settings**. A supported recipe writes directly to the resolved recipe folders. Spektrafilm can create resolved subfolders after confirmation. For other destinations or delivery formats, use the batch folder picker when offered. **Add Suffix** uses the next available native filename. **Skip** keeps files present when the batch is approved. **Overwrite** replaces verified files in direct recipe folders. When several jobs queue the same empty filename, the last successful export to that name remains. Each image uses its own saved look and recipe watermark. Images with Spektrafilm switched off use Capture One’s development as the source. **Stop batch** cancels the queue while Spektrafilm is checking the files. During an accepted export, **Cancel export** skips the current image and **Stop after this image** lets it finish before stopping the queue.

Capture One’s **Export** and **Export with Previous Settings** also use this queue when you export multiple selected images and at least one needs Spektrafilm. **Export** shows Capture One’s recipe confirmation. When all selected images have Spektrafilm switched off, Capture One handles the export normally.

If the filename includes **Output Counter**, confirming a supported direct batch reserves one number per selected photo, including files kept by **Skip**. **Add Suffix** finds the next available filename for that photo without changing its assigned number. Canceling before confirmation leaves the counter alone. On Capture One 16.4.6, the folder template treats `[3 Digit Counter]` as literal text. Use the **Naming** tool to include the number in the filename.

If Capture One closes during a batch, reopen the same catalog and choose **Resume interrupted batch**. Confirm the original destination to continue verified jobs at their approved filenames. If Capture One lost the reserved counter range, the confirmation shows the exact advance needed. Approving it keeps the saved filenames and your current increment. Spektrafilm checks the saved file's checksum and its identity when Windows supplies one. Overwrite batches require a recorded identity before replacing an approved file on recovery. A changed file, look or recipe can leave its job pending, while jobs at independent unchanged paths can continue. **Discard interrupted batch** clears the pending jobs and keeps the files already exported.

You can enable several supported Export Recipes for one photo or a selection. Each recipe keeps its own format, dimensions, profile, name and destination. Use 16-bit TIFF, PNG, PSD or PSB recipes with resolvable destinations. The batch checks every recipe before writing files. Capture One shares the same counter value across the recipes for a photo and advances to the next number when its last enabled recipe uses the Counter token.

Recipes with the same image size, crop and input sharpening can share one RAW development and film render if there is enough memory, even when another recipe sits between them. Capture One's recipe order remains intact and each file uses its own output colour profile and delivery settings.

Export supports a canvas up to 100 megapixels and 16,384 pixels per edge when system and GPU memory allow it. Grain synthesis supports up to 32 megapixels. Choose a smaller Export Recipe if a requested frame exceeds these limits. Turn off **Enable Spektrafilm** for the variants you want to export through Capture One alone.

### .cube export

Choose a 33- or 65-point LUT from **Presets and LUT export**. The LUT uses the same Vulkan film engine as image processing, with sRGB input and output and the selected look strength. Before export, the panel lists image-dependent effects outside the LUT, such as grain, halation, diffusion and sharpening. **Cancel LUT export** preserves any existing destination until the new file commits. Keep the attribution in the LUT header if you share it. [Profile and LUT license](upstream-spektrafilm/SPEKTRAFILM_LICENSE.txt)

The bundled renderer describes its supported settings in `renderer/parameter-capabilities.json`. The panel checks that description before loading its controls. Hanatos 2025 and 2026 appear when the selected film stock has the matching calibration. When you choose a different stock, Spektrafilm keeps your method if available and otherwise selects an available one. A saved look that requires missing calibration keeps its original settings and reports the problem. The Windows still workflow exposes Print Simulation and Scan Film, including scan inversion.

Each new Windows ZIP includes a generated `CAPABILITIES.md` with the verified Capture One hosts, worker settings, value ranges and defaults, and an inventory of the native panel controls. The package manifest records the document's checksum.

### Optional Python reference runtime

The Capture One panel and its LUT exporter use the bundled Vulkan renderer. For the separate scientific Python worker, install Windows x64 CPython 3.13 and run **Setup LUT Export.cmd**. Setup checks the exact wheel hashes, verifies dependencies and renders a test stock before selecting the new environment. A failed setup keeps the previous environment available.

For offline setup, download the locked wheels on a connected Windows x64 CPython 3.13 machine, then copy the wheelhouse to the offline system.

```powershell
py -3.13 -m pip download --only-binary=:all: --require-hashes -r requirements-lut.txt --dest .\wheelhouse
.\Setup-LutExport.ps1 -Wheelhouse .\wheelhouse
```

## Troubleshooting and uninstall

| Symptom | What to do |
| --- | --- |
| The Spektrafilm tab is missing after restart | Close every Capture One window and launch again through **Spektrafilm for Capture One**. Open the catalog selected at launch. |
| Launcher reports a version mismatch | Select the x64 Capture One 16.4.6.2414 installation. |
| Viewer is slow | Select a smaller Viewer and drag-preview resolution. Lower the grain synthesis sample count if you are using synthesis. |
| The Viewer shows Capture One’s proofed source | Turn off **Recipe Proofing**. If you selected a named profile in **View → Proof Profile**, choose **Selected Recipe** to resume the live film preview. Film edits still save while the preview is paused. |
| Viewer stops after a processing error | Choose **Retry Viewer** to render the current photo again with its saved look. |
| Spektrafilm cannot connect to Capture One Export | If the warning names the Export confirmation, reopen **Export** to reconnect it. If the connection failed at startup, restart Capture One through the Spektrafilm shortcut. |
| Launcher finds an open or busy catalog | Open it in Capture One normally, close it, and retry. |
| Launcher reports a network catalog timeout | Reconnect the share or mapped drive and launch Spektrafilm again. The initial and final checks have eight-second deadlines. The pre-launch backup has two minutes. If a large catalog repeatedly exceeds that time, open a local copy or use a faster connection. |
| GPU or startup error | Run `.\Start-Spektrafilm.ps1 -CheckOnly` in PowerShell from the installed folder. It checks the release files, Capture One build and a Vulkan test frame. |

Diagnostic logs and joint backups are under `%LOCALAPPDATA%\FilmToolsForCaptureOne`. Backup rotation keeps the latest five managed sets and preserves manual copies and sets whose checksums fail. A changed database copy passes SQLite integrity verification before publication and backup rotation. Each database backup has matching `.spektrafilm.zip` and `.manifest.json` files containing its saved looks, pending recovery records and checksums. Keep all three together. A look-only change creates a new backup even if the catalog database hash is the same. Original images and Capture One previews need their own backups.

Use **Copy support details** in the Spektrafilm tool menu to copy the build versions, Viewer status, native Export route and look save status. The report identifies what each histogram and picker measures, the Viewer encoding and Capture One Recipe Proofing state. It also reports the Windows display mode for the active Viewer and, when available, separate fingerprints for the ICC associated in Windows and the ICC reported by Capture One. The report identifies when it falls back to querying the main window. The copied report contains no file paths or image data. The local diagnostic log keeps the active file and one previous generation.

To restore a backup, open PowerShell in the Spektrafilm installation folder. Choose a new catalog filename and run the preview. Add `-Apply` to the same command when the preview shows the intended path. The script verifies the database copy and restores variant looks and pending edits for the new location.

```powershell
.\Restore-SpektrafilmCatalog.ps1 -BackupDatabase 'C:\Backups\Catalog.cocatalogdb' -DestinationDatabase 'D:\Restored\Catalog.cocatalogdb'
```

For a moved or copied catalog, open its new location through the Spektrafilm launcher. The launcher recovers looks when one verified source matches the catalog byte for byte. The new path gets its own saved looks. If the catalog database has changed, the shortcut offers to recover a matching backup after verifying the native catalog and saved variants. From PowerShell, use `-RecoverUpdatedCatalogLooks` to approve that verification and recovery, or `-SkipCatalogLookRecovery` to launch without discovery.

When a single source matches, the launcher can carry newer edits still saved under the old path, including when the archived look ZIP is empty. Spektrafilm records a variant’s catalog and RAW IDs when saving its look. Those IDs let recovery verify a variant created after the catalog backup. If the launcher cannot verify a variant or several source paths match, choose a backup explicitly.

Close Capture One, use `-SavedLooksOnly` with the existing destination and add `-AllowUpdatedCatalog` if the database has changed. To recover current local edits for the chosen source, add `-LatestLocalLooks`. The preview checks the variant identities. Add `-Apply` to recover the verified looks. The restore preserves any saved looks already at the destination.

If the related destination no longer contains a variant that had only a native Grain restore record, the restore leaves that record at the source and recovers the other edits. A missing variant with a saved film look still stops the restore.

To archive grain-only receipts after deleting variants, close Capture One and select an earlier verified backup from the same catalog path. The preview checks that each candidate still matches the saved receipt and that the variant existed in the backup and is absent from the current catalog. Add `-Apply` to move the verified receipts into that catalog’s `Look recovery` scope under `Deleted grain`. Later joint backups include those bytes. If you need an active receipt for the deleted variant again, restore from the backup that still contains the variant and its active receipt.

```powershell
.\Restore-SpektrafilmCatalog.ps1 -BackupDatabase 'C:\Backups\Catalog.cocatalogdb' -DestinationDatabase 'D:\Photos\Catalog.cocatalogdb' -ArchiveDeletedGrain
```

If a restore stops partway through, rerun the original command with `-Apply`. For an existing catalog, the Spektrafilm launcher can also resume the restore before it opens Capture One. Keep the original backup files together until the restore finishes. A retry checks any files already published and preserves them if they changed.

To uninstall, close Capture One, delete the **Spektrafilm for Capture One** desktop shortcut, and remove the installation folder printed by the installer. Keep the saved looks and catalog backups under `%LOCALAPPDATA%\FilmToolsForCaptureOne` if you want to use them later. If you used portable mode, remove the extracted folder.

## Build from source

Building requires Windows x64, Visual Studio 2022 with Desktop development with C++, CMake 3.24 or newer, a Vulkan SDK, the .NET 8 SDK, 64-bit Python 3.13 and a local installation of Capture One 16.4.6.2414. Supply the separate optical and spectral inputs for a local build as described in the [third-party notices](THIRD-PARTY.md#windows-distribution-status). From the repository in PowerShell, point `$python` to your Python 3.13 executable and run:

```powershell
& $python -m pip install -r .\requirements-build.txt
.\Build-Windows.ps1 -BuildPanel -StageRuntime -PythonPath $python
.\Start-Spektrafilm.ps1 -CheckOnly
```

Tagged release packaging reruns the Windows contracts and Vulkan smoke test against the staged runtime. The package manifest records the result fingerprint. Licensed Capture One tests run separately on a controlled Windows system.

To include the 16.9.1.3943 panel alongside 16.4, install both host versions and the .NET 10 SDK. Supply the second application directory when staging. The launcher selects the panel and verifies its Capture One dependencies for the chosen installation. You can preflight either host explicitly.

```powershell
$trial = 'C:\Program Files\Capture One\Capture One 16.9'
.\Build-Windows.ps1 -BuildPanel -StageRuntime -PythonPath $python -AdditionalCaptureOneDirectory $trial
.\Start-Spektrafilm.ps1 -CheckOnly -CaptureOnePath (Join-Path $trial 'CaptureOne.exe')
```

Use `-AdditionalDotnetPath` if your .NET 10 SDK is installed separately. The renderer is shared between the two panel builds.

Use `-VulkanSdkPath` to specify a Vulkan SDK location or `-CaptureOneDirectory` for a custom Capture One installation. The build runs the renderer smoke test by default. Release packaging is paused during the data review. See the [upstream build and changes](UPSTREAM-CHANGES.md) and [third-party notices](THIRD-PARTY.md).

`-Development` explicitly labels local test packages, including builds containing uncommitted changes. Public release packaging omits that switch and requires clean committed source, a matching `v<Version>` tag, passed renderer smoke tests, and matching runtime/source manifests. A partial rebuild or changed shader/table is rejected. The manifest records source, host assembly and runtime hashes without redistributing Capture One components.

## Run the contract tests

Run `./Test-Windows.ps1` from a Windows checkout with the .NET 8 SDK or newer. This tests saved-state and renderer contracts, viewer geometry, exact 16-bit output, release manifests, and installation into disposable folders. It does not open Capture One or use the real Desktop. Logs and JSON summaries are written to `.test-results`.

Add `-Gpu -PythonPath $python` after staging a renderer to run the Vulkan smoke suite as well. GitHub's Windows contract jobs run with read-only repository permissions and no private credentials. Check each job's summary for the GPU and licensed Capture One test status. Validate Capture One versions separately on the exact licensed host.

## Contribute a compatibility fix

For ongoing development, start with the [handover](HANDOVER.md) and [current audit task status](qa/AUDIT-FIX-STATUS.json). They distinguish completed delivery steps, remaining acceptance work and the tested/installed runtime revision.

Changes for newer Capture One builds can be submitted from a fork. Push your fix to your fork, then open a pull request against `experimental/unchecked-capture-one`. [Fork and pull request instructions](https://github.com/nothing-complex/spektrafilm-for-capture-one/tree/experimental/unchecked-capture-one#contribute-a-compatibility-fix)

Run the Windows contracts locally when targeting an older branch without the workflow. On branches with the workflow, GitHub may ask a maintainer to approve a run from a fork. [GitHub Actions approval for forks](https://docs.github.com/en/actions/how-tos/manage-workflow-runs/approve-runs-from-forks)

A host compatibility patch should include the exact executable build, the `CaptureOne.dll` SHA-256 and disposable-catalog results for attachment, high-depth development, export, Undo and teardown. The supported entries live in `capture-one-hosts.json`. [GitHub fork pull requests](https://docs.github.com/en/pull-requests/how-tos/create-pull-requests/creating-a-pull-request-from-a-fork)


## Support development

- Capture One integration — [Luka Kauzlaric on Ko-fi](https://ko-fi.com/lukakauzlaric)
- Original spektrafilm research, simulation, and film profiles — [Andrea Volpato on Buy Me a Coffee](https://buymeacoffee.com/andreavolpato)
- spektrafilm OFX and Vulkan renderer — [Aedan Diez on Ko-fi](https://ko-fi.com/aedandiez)

## Credits

Andrea Volpato created the original spectral simulation and built the film profiles from real sensitometry and dye data. Aedan Diez built the Vulkan-powered OFX port that makes it practical to use the engine interactively. Both projects are worth exploring. [Andrea's spektrafilm](https://github.com/andreavolpato/spektrafilm) · [Aedan's spektrafilm OFX](https://spektrafilm.114c.de/)

Capture One integration by [Luka Kauzlaric](https://www.lukakauzlaric.com). I'm also building [Lensflare](https://www.lensflare.io).

ThomCoffee (tkawecki on GitHub) brought the integration to Windows Capture One 16.9.0.3894. Their Darkroom fork informed the visible-region Viewer, native recipe counters, render reuse across compatible recipes and the 16.9 Export dialog binding. Both projects use `%LOCALAPPDATA%\FilmToolsForCaptureOne` by default. Use separate test catalogs and look data when comparing them, and back up your saved looks first. [Spektrafilm Darkroom for Capture One](https://github.com/tkawecki/spektrafilm-darkroom-capture-one/releases/tag/v1.4.0)

Spektrafilm for Capture One is an unofficial integration developed independently of Capture One and the upstream authors. The integration is distributed under the GNU GPL v3. The independent Diffuse option reuses Aedan Diez’s GPL Vulkan filter model. The Lens controls use an independently implemented radial RGB sampler. [Radial camera model](https://docs.opencv.org/3.4.1/d4/d94/tutorial_camera_calibration.html) Film profiles and direct derivatives have separate CC BY-SA 4.0 terms. [GPL v3](LICENSE) · [Profile and LUT license](upstream-spektrafilm/SPEKTRAFILM_LICENSE.txt)
