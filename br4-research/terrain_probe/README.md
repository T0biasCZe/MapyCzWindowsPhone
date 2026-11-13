Offline probes for terrain-v1 detail per zoom (see ../PHONE-3D-LOD-PLAN.md section 1.1).
Needs python + numpy + Pillow; fetches https://vectmap.mapy.cz/wasm/tiles/terrain-v1/{z}-{x}-{y}.

- terrain_world.py <cache_dir>  - 12 sites (user's list), tile chain z8..z18, residual vs bicubic parent. THE main test.
- terrain_kernel.py <path to terrain_world.py> <cache_dir> - bilinear vs bicubic a=-0.5/-0.75/-1.0 (server uses a=-0.5).
- terrain_detail.py / terrain_detail2.py <dir with terr_*.png> - the first Chopok-only chain tests.
Detection rule that works: max |residual| <= 0.12 m => pure interpolation (rms and PNG size do not work).
