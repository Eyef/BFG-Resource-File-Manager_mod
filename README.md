BFG Resource File Manager MOD
=========================

This is a file manager for DOOM 3 BFG Edition/DOOM 3 (2019) .resources files.
It allows you to see, extract, delete, preview and edit the files inside .resources files.
Also it allows you to create and edit .resource files.

THE PROJECT HAS PRE_BUILD BINARIES (.EXE FILES) HERE: https://github.com/Eyef/BFG-Resource-File-Manager_mod/releases
YOU DONT HAVE TO FOLLOW THE INSTRUCTIONS BELOW. THOSE INSTRUCTIONS ARE FOR DEVELOPERS WHO WANT TO TEST OR CONTRIBUTE TO THE PROJECT.
IF YOU ARE A LINUX USER MAKE SURE TO DOWNLOAD AND INSTALL THE MONO PROJECT: https://www.mono-project.com/download/stable/#download-lin

Differences from the original BFG Resource File Manager 1.0.7
=============================================================

- Added scroll bars to the .bimage preview window, allowing you to see the entire images when this tool is running in windowed mode or on a small screen.
- Added panel with bimage information (image size in pixels, texture type and format)
- Extended idwav player functionality (now displays file duration in seconds, file format, number of channels, sample rate, added simple progress bar)
- Fixed an error that occurred when cancelling file export after selecting a path for saving.
- Added preview of dat font files (48.dat) as a table of characters with their metrics, as well as the number of glyphs in the font, ascender and descender values.
- Added preview of 3D models (.bmd5mesh, .blwo and .base) with a built-in software renderer: drag to orbit, right-drag to pan, mouse wheel to zoom, double-click or R to reset the view. For .bmd5mesh models the viewer finds the matching .bmd5anim clips in the current .resources file or the neighbouring archives, plays them with skinned animation, and offers a "Bind pose" entry plus a Play/Pause button (Space); the current animation frame is shown in the lower-left corner of the preview. When the model has an idle clip, the "Bind pose" entry shows that clip's first frame: the authored bind pose of some view models leaves a held prop beside the hand (the soulcube cube floats to the side of the open palm), while the idle rest pose holds it above the hand. Clips are grouped by the animation subfolder below the model's folder: a model that sits directly in a shared folder (for example models/md5/chars/) opens with its own clips, and the "Set" list lets you switch to the clips of a character subfolder such as sarge, swann or the marscity cinematics. A model with its own subfolder (for example chars/campbell/) opens with all of its clips and can be narrowed to its own folder or a subfolder. This keeps other characters out of the default list while still making cinematic sets reachable. The default camera looks at the front of the model. Material-deform helper triangles (such as the eye markers on head models) are hidden by default and can be shown with the "Show helper geometry" checkbox. Humanoid bodies also get a "Head" selector: choose a head model from the shared md5/heads/, md5/characters/npcs/heads/ or md5/characters/npcs/zheads/ folders and the viewer attaches it at the body's Shoulders joint. Player bodies that live in _common.resources (spplayer and d3xp_spplayer) automatically get their matching player head from the first map archive that contains it, because the game duplicates those heads into each level archive instead of keeping them in the shared archive. The head follows the joint's position and its rotation relative to the bind pose (as the engine's oriented joint binding does), copies the neck/head control joints like the engine's CopyJointsFromBodyToHead, and gives the head its own facial clip list. Selecting a head that has a matching animation set (for example sarge or swann) switches the body Set automatically. The renderer also resolves the diffuse texture of every surface: it reads the material declaration from materials/*.mtr, follows its diffusemap to the generated/images/*.bimage entry (searching the open archive and its neighbours) and samples the decoded RGBA image with perspective-correct UVs. The "Show textures" checkbox toggles this, and surfaces whose material or image cannot be found fall back to the flat shaded colour. Material stages keep their engine blend mode, so additive muzzle flashes lose their black background, filter/modulate stages such as hair cards and eye overlays multiply the scene instead of drawing an opaque rectangle, and alpha-blended surfaces are drawn back to front. The alphaTest threshold is honoured for cut-out surfaces such as teeth, and image programs like makealpha() are resolved from their generated/images/ subfolder, which keeps the Campbell eye mask and similar masked materials intact. Lit alpha-tested surfaces use the engine's separate coverage image (the generated #__1000 entry, whose green channel is sampled as alpha), so cut-out cards such as the soulcube ring and knife decals are masked instead of being drawn as opaque quads; unlit alpha-tested surfaces test the Y (luminance) channel of a YCoCg diffuse, matching texture_color.ps.hlsl. Screen-space effect cards that use "deform sprite" without a color map (heat haze and distortion surfaces) are hidden instead of being drawn as grey quads, muzzle-flash sprite cards with a real texture still render (but only while an attack/fire clip is selected, matching the engine's shader-parm timing, so the sentry no longer carries a permanent flash plane during idle), and glass materials that use the engine's built-in _black image are drawn black rather than flat grey. Tinted glass that uses the engine's "blend gl_zero, gl_one_minus_src_color" stage darkens the scene by (1 - source colour), so the swann sunglasses no longer show a black rectangle and black texture borders become a no-op. Lit translucent stages without an explicit blend use the engine's additive lighting interaction, so the dropship_sticker / "transport 4409" decal adds its grey UAC/TRANSPORT/4409 logo to the hull while its black background adds nothing; the preview softens that additive term (reduced exposure and a screen curve) because the engine tone-maps an HDR buffer and a flat 8-bit preview would otherwise clip the logo to white. The Y (luminance) channel of a YCoCg image is used as coverage only for stages that actually blend by texture alpha. Meshes under models/items/flashlight/ without a material declaration are hidden as nodraw helper cards, which removes the grey plane beside the sentry weapon. Materials that declare only a bump and/or specular map (no diffusemap) are hidden as well, matching the engine's implicit-stage rules; this removes the opaque white drool film that used to stick out of the pinky's mouth. Some meshes use placeholder material names that are not declared anywhere and only become textured after an entity applies a .skin file. The viewer scans the related archives for .skin files and offers a "Skin" selector when one of them replaces a material that would otherwise be untextured. The D3XP player body (d3xp_spplayer) is the main case: its belt2 and helmet3 surfaces are mapped by skins/characters/player/d3xp_sp to the real belt and helmet materials, so that skin is selected automatically and the formerly white belt and helmet are drawn with their textures.
- Added Help - About menu item to the main window of the tool, which opens a small window with the version number of this tool, its author and a link to github.
- Following the addition of support for 3D models, further optimization was carried out: Speed-ups for the 3D model viewer: materials (.mtr) and decoded textures are cached for the lifetime of the open archive (previously they were re-parsed and re-decoded on every model open), file lookups inside the open archive and its neighbours use dictionaries instead of linear scans, the preview reuses its per-mesh buffers between frames, and animated skins skin into reused buffers. The viewer also gained a "Wireframe" checkbox, an "Export OBJ..." button (writes a Wavefront OBJ with an MTL file and PNG textures at the current on-screen pose) and a "Screenshot..." button (saves the current frame as PNG).
- Fixed critical errors in WAV file headers. Now files with ADPCM, XMA2 and Extensible formats open correctly in sound editors (GoldWave, etc.), thanks to: 
Addition and correct filling of fact-chunk.
Precise calculation of chunk sizes and number of samples.
Format conformity to Microsoft WAVEFORMATEX and RIFF WAVE specifications.

Build it yourself (BIY)
=======================

Windows:
- Install Microsoft Visual Studio (2017 or later) Community (is free to download and Install)
- Open the ResourceFileEditor.sln
- Select the desired configuration (Debug or Release)
- right click the ResourceFileEditor Project and select build
- go to the bin folder and you will find the binary inside the folder coresponding to the selected profile

Linux:
- Install mono-project
- Install nuget
- with the terminal go to the location of the project (where the .sln is).
- type `nuget install`
- type msbuild /t:build /p:Configuration=<desired configuration (Debug or Release)>

nuget Depedencies Licenses
==========================

- StbImageSharp - Public Domain
- StbImageWriteSharp - Public Domain
- BCnEncoder.Net45 - MIT or Unlicensed
- System.Numerics.Vector - MIT


