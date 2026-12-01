# Third Party Notices

This package contains third-party material under the licenses below.

## High Definition Render Pipeline (HDRP)

Component: `Editor/LiSPSMHdrpPatch.cs` contains a few lines of HDRP 17.6.0's `Runtime/Lighting/LightLoop/HDShadow.hlsl`
(the end of `GetDirectionalShadowAttenuation()` and an include line), which the installer uses to find and restore
that code in the project's own copy of HDRP. The installer changes that copy in the user's project; this package
does not redistribute HDRP.

Copyright © Unity Technologies ApS.

License: Unity Companion License, https://unity.com/legal/licenses/unity-companion-license
