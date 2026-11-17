"""Converts a binary FBX model (static, or skinned with an animation) into the app's simple .mdl format (MDL2).

usage: python fbx2mdl.py in.fbx out.mdl --height 1.75 [--stack "<animation stack name>"] [--fps 24] [--long-axis] [--yaw degrees] [--length metres] [--colour material=r,g,b] [--textures DIR [--tex-size N] [--tex-max name=N ...]] [--auto-roll | --roll degrees (about the long axis, after --yaw)]
       python fbx2mdl.py in.fbx --list            (lists the animation stacks)

With --textures DIR the textures the materials use are looked up in DIR (any of png/bmp/jpg/tga with the same name; empty files count as
missing, and a material with a missing texture falls back to its colour), reduced to at most N pixels (default 1024; --tex-max stin=128 sets one texture's own limit, by file name without extension) and written next to the
.mdl as <name>_<slot>.png; the submeshes refer to them by slot. Without it every textured material uses slot 0 (one texture, supplied separately).
Identical vertices are merged, so the vertex count is the real one, not three per triangle.
Needs numpy. The phone has no FBX reader and no skinning in its shader, so everything is prepared here: the mesh is
brought to its bind pose in world space, scaled to the given height (metres), centred on x/z, set on y = 0 and turned to
face +z (skinned models: the way the feet point; static ones: with --long-axis the longest horizontal axis becomes z); the
animation is sampled to one skinning matrix per bone per frame, so the app only blends up to 4 of them per vertex.

MDL3, little endian:
  'MDL3', uint32 vertexCount, uint32 indexCount, float32 lengthMetres (the longest side), uint32 boneCount, uint32 frameCount, float32 fps
  uint32 submeshCount, then per submesh: uint32 firstIndex, uint32 indexCount, uint32 textureSlot   (the index list is sorted by texture)
  vertexCount * 12 float32   x y z, nx ny nz, u v, r g b texMix   (v already flipped for D3D; texMix 1 = the texture, 0 = the colour)
  vertexCount * 4 uint8      bone indices      } only when boneCount > 0
  vertexCount * 4 uint8      bone weights (sum 255)
  indexCount * uint16        triangle list
  frameCount * boneCount * 12 float32   3x4 skinning matrices, row major (m00 m01 m02 tx, m10 ... )   } only when boneCount > 0
"""
import sys, math, struct, zlib
import numpy as np

KTIME = 46186158000.0


# ---------------------------------------------------------------- FBX reading
class Node:
    def __init__(self, name):
        self.name = name
        self.props = []
        self.children = []

    def find(self, name):
        return [c for c in self.children if c.name == name]

    def first(self, name):
        r = self.find(name)
        return r[0] if r else None


def parse(path):
    d = open(path, 'rb').read()
    ver = struct.unpack_from('<I', d, 23)[0]
    pos = 27
    root = Node('root')
    while True:
        n, pos = read_node(d, pos, ver >= 7500)
        if n is None:
            break
        root.children.append(n)
    return root


def read_node(d, pos, wide):
    if wide:
        end, nprops, plen = struct.unpack_from('<QQQ', d, pos)
        pos += 24
    else:
        end, nprops, plen = struct.unpack_from('<III', d, pos)
        pos += 12
    nl = d[pos]
    pos += 1
    if end == 0:
        return None, pos
    node = Node(d[pos:pos + nl].decode('latin1'))
    pos += nl
    for _ in range(nprops):
        t = chr(d[pos]); pos += 1
        if t == 'Y': v = struct.unpack_from('<h', d, pos)[0]; pos += 2
        elif t == 'C': v = d[pos]; pos += 1
        elif t == 'I': v = struct.unpack_from('<i', d, pos)[0]; pos += 4
        elif t == 'F': v = struct.unpack_from('<f', d, pos)[0]; pos += 4
        elif t == 'D': v = struct.unpack_from('<d', d, pos)[0]; pos += 8
        elif t == 'L': v = struct.unpack_from('<q', d, pos)[0]; pos += 8
        elif t in 'fdlib':
            cnt, enc, clen = struct.unpack_from('<III', d, pos); pos += 12
            raw = d[pos:pos + clen]; pos += clen
            if enc == 1: raw = zlib.decompress(raw)
            v = list(struct.unpack('<%d%s' % (cnt, {'f': 'f', 'd': 'd', 'l': 'q', 'i': 'i', 'b': 'b'}[t]), raw))
        elif t == 'S':
            ln = struct.unpack_from('<I', d, pos)[0]; pos += 4
            v = d[pos:pos + ln].decode('latin1'); pos += ln
        elif t == 'R':
            ln = struct.unpack_from('<I', d, pos)[0]; pos += 4
            v = d[pos:pos + ln]; pos += ln
        else:
            raise Exception('property type ' + t)
        node.props.append(v)
    while pos < end:
        c, pos = read_node(d, pos, wide)
        if c is None:
            break
        node.children.append(c)
    return node, end


def name_of(node):
    return node.props[1].split('\x00')[0] if len(node.props) > 1 and isinstance(node.props[1], str) else ''


def prop(node, key, default):
    p70 = node.first('Properties70')
    if p70:
        for p in p70.children:
            if p.props and p.props[0] == key:
                return list(p.props[4:7]) if len(p.props) >= 7 else p.props[4]
    return default


# ---------------------------------------------------------------- matrices
def rot_matrix(deg):
    rx, ry, rz = [math.radians(v) for v in deg]
    cx, sx, cy, sy, cz, sz = math.cos(rx), math.sin(rx), math.cos(ry), math.sin(ry), math.cos(rz), math.sin(rz)
    X = np.array([[1, 0, 0, 0], [0, cx, -sx, 0], [0, sx, cx, 0], [0, 0, 0, 1.0]])
    Y = np.array([[cy, 0, sy, 0], [0, 1, 0, 0], [-sy, 0, cy, 0], [0, 0, 0, 1.0]])
    Z = np.array([[cz, -sz, 0, 0], [sz, cz, 0, 0], [0, 0, 1, 0], [0, 0, 0, 1.0]])
    return Z @ Y @ X          # FBX eEulerXYZ


def translate(t):
    m = np.eye(4); m[:3, 3] = t; return m


def scaling(s):
    return np.diag([s[0], s[1], s[2], 1.0])


def fbx_matrix(values):
    return np.array(values, dtype=float).reshape(4, 4).T       # FBX stores matrices column by column


class Scene:
    def __init__(self, path):
        root = parse(path)
        self.root = root
        obj = root.first('Objects')
        self.byid = {c.props[0]: c for c in obj.children if c.props and isinstance(c.props[0], int)}
        self.models = {i: c for i, c in self.byid.items() if c.name == 'Model'}
        self.parent = {}
        self.links = []            # (child, parent, property)
        for c in root.first('Connections').children:
            kind, child, par = c.props[0], c.props[1], c.props[2]
            self.links.append((kind, child, par, c.props[3] if len(c.props) > 3 else None))
            if kind == 'OO' and child in self.models and par in self.models:
                self.parent[child] = par

    def children_of(self, target, name):
        """Objects named `name` connected to `target` (child -> target), in file order."""
        return [self.byid[c] for kind, c, p, _ in self.links if p == target and c in self.byid and self.byid[c].name == name]

    def local_matrix(self, mid, override=None):
        m = self.models[mid]
        t = prop(m, 'Lcl Translation', [0, 0, 0]); r = prop(m, 'Lcl Rotation', [0, 0, 0]); s = prop(m, 'Lcl Scaling', [1, 1, 1])
        if override:
            t = override.get('T', t); r = override.get('R', r); s = override.get('S', s)
        pre = prop(m, 'PreRotation', [0, 0, 0]); post = prop(m, 'PostRotation', [0, 0, 0])
        return translate(t) @ rot_matrix(pre) @ rot_matrix(r) @ np.linalg.inv(rot_matrix(post)) @ scaling(s)

    def world(self, mid, overrides=None, cache=None):
        if cache is not None and mid in cache: return cache[mid]
        w = self.local_matrix(mid, (overrides or {}).get(mid))
        if mid in self.parent: w = self.world(self.parent[mid], overrides, cache) @ w
        if cache is not None: cache[mid] = w
        return w


# ---------------------------------------------------------------- mesh
def read_geometry(scene, model_id):
    """Triangles of the mesh model: lists of (control point, normal, uv, material slot), plus the control points."""
    geom = None
    for kind, child, par, _ in scene.links:
        if par == model_id and child in scene.byid and scene.byid[child].name == 'Geometry': geom = scene.byid[child]
    g = geom
    V = g.first('Vertices').props[0]
    PVI = g.first('PolygonVertexIndex').props[0]
    ln = g.first('LayerElementNormal'); lu = g.first('LayerElementUV'); lm = g.first('LayerElementMaterial')
    N = ln.first('Normals').props[0]; NI = ln.first('NormalsIndex').props[0] if ln.first('NormalsIndex') else None
    nmap = ln.first('MappingInformationType').props[0]
    U = lu.first('UV').props[0]; UI = lu.first('UVIndex').props[0] if lu.first('UVIndex') else None
    mats = lm.first('Materials').props[0] if lm else [0]
    mmap = lm.first('MappingInformationType').props[0] if lm else 'AllSame'
    tris = []
    poly = []
    pidx = 0
    for i, raw in enumerate(PVI):
        end = raw < 0
        vi = ~raw if end else raw
        ni = (NI[i] if NI else i) if nmap == 'ByPolygonVertex' else vi
        ui = UI[i] if UI else i
        poly.append((vi, N[ni * 3:ni * 3 + 3], (U[ui * 2], 1.0 - U[ui * 2 + 1])))
        if end:
            slot = mats[pidx] if mmap == 'ByPolygon' else (mats[0] if mats else 0)
            for k in range(1, len(poly) - 1):
                tris.append((poly[0], poly[k], poly[k + 1], slot))
            poly = []
            pidx += 1
    return geom, V, tris


def material_info(scene, material):
    colour = prop(material, 'DiffuseColor', prop(material, 'Diffuse', [0.8, 0.8, 0.8]))
    textured = any(kind == 'OP' and p == material.props[0] and c in scene.byid and scene.byid[c].name == 'Texture' and prop_name == 'DiffuseColor'
                   for kind, c, p, prop_name in scene.links)
    return colour, textured


def material_texture_file(scene, material):
    for kind, c, p, prop_name in scene.links:
        if kind == 'OP' and p == material.props[0] and prop_name == 'DiffuseColor' and c in scene.byid and scene.byid[c].name == 'Texture':
            t = scene.byid[c]
            names = [x.props[0] for x in t.children if x.name in ('RelativeFilename', 'FileName') and x.props]
            if names: return names[-1].replace('\\', '/').split('/')[-1]
    return None


def find_texture_file(directory, name):
    import os
    stem = os.path.splitext(name)[0].lower()
    for f in sorted(os.listdir(directory)):
        if os.path.splitext(f)[0].lower() == stem and f.lower().endswith(('.png', '.bmp', '.jpg', '.jpeg', '.tga')):
            full = os.path.join(directory, f)
            if os.path.getsize(full) > 0: return full
    return None


def main():
    args = sys.argv[1:]
    src = args[0]
    scene = Scene(src)
    obj = scene.root.first('Objects')
    stacks = [c for c in obj.children if c.name == 'AnimationStack']
    if '--list' in args:
        for s in stacks:
            stop = prop(s, 'LocalStop', 0)
            print(repr(name_of(s)), 'length', (stop or 0) / KTIME, 's')
        return
    out = args[1]
    height = float(args[args.index('--height') + 1]) if '--height' in args else None
    fps = float(args[args.index('--fps') + 1]) if '--fps' in args else 24.0
    stack_name = args[args.index('--stack') + 1] if '--stack' in args else None
    long_axis = '--long-axis' in args

    mesh_models = [mid for mid, m in scene.models.items() if any(k == 'OO' and p == mid and c in scene.byid and scene.byid[c].name == 'Geometry' for k, c, p, _ in scene.links)]

    # ---- bones: every cluster's limb, in a fixed order
    bones = []        # model ids
    bone_index = {}
    skins = {}        # mesh model -> {control point: [(bone, weight)]}, bind matrix
    link_matrix = {}  # bone -> its world matrix at rest, in the scene
    tl_first = []     # (bone, TransformLink) of one cluster, to find the skin's own frame
    for mid in mesh_models:
        geom = [scene.byid[c] for k, c, p, _ in scene.links if p == mid and c in scene.byid and scene.byid[c].name == 'Geometry'][0]
        weights = {}
        bind = None
        for deformer in scene.children_of(geom.props[0], 'Deformer'):
            if deformer.props[2] != 'Skin': continue
            for cluster in scene.children_of(deformer.props[0], 'Deformer'):
                limb = [c for k, c, p, _ in scene.links if p == cluster.props[0] and c in scene.models]
                if not limb: continue
                b = limb[0]
                if b not in bone_index:
                    bone_index[b] = len(bones); bones.append(b)
                idx = cluster.first('Indexes'); wts = cluster.first('Weights')
                # The cluster's TransformLink is expressed in the mesh's own bind space (a fixed change of axes from the scene), so the rest
                # pose is taken from the scene hierarchy itself: the skinning matrix is world(t) * inverse(world at rest).
                link_matrix[b] = fbx_matrix(cluster.first('TransformLink').props[0])
                if not tl_first: tl_first.append((b, fbx_matrix(cluster.first('TransformLink').props[0])))
                if bind is None and cluster.first('Transform'): bind = fbx_matrix(cluster.first('Transform').props[0])
                if idx:
                    for ci, w in zip(idx.props[0], wts.props[0]):
                        weights.setdefault(ci, []).append((bone_index[b], w))
        skins[mid] = (weights, bind)
    skinned = len(bones) > 0
    # The skin lives in its own frame (the cluster's TransformLink is the bone's bind matrix there): a fixed change of axes A from the
    # scene, with the root's scale taken out. `to_skin` brings scene positions into it.
    to_skin = np.eye(4)
    if skinned:
        b0, tl0 = tl_first[0]
        w0 = scene.world(b0)
        root_scale = np.linalg.norm(w0[:3, 0])
        to_skin = scaling([1 / root_scale] * 3) @ (tl0 @ np.linalg.inv(w0))
    rigid_bone = {}     # a mesh without a skin of its own rides on the nearest limb above it
    if skinned:
        for mid in mesh_models:
            if skins[mid][0]: continue
            a = scene.parent.get(mid)
            while a is not None and scene.models[a].props[2] != 'LimbNode':
                a = scene.parent.get(a)
            if a is None: raise Exception('rigid mesh without a limb: ' + name_of(scene.models[mid]))
            key = ('rigid', a)
            if key not in bone_index:
                bone_index[key] = len(bones); bones.append(key)
                link_matrix[key] = scene.world(a)
            rigid_bone[mid] = bone_index[key]
    if skinned and len(bones) > 255: raise Exception('too many bones')

    # ---- vertices in bind-pose world space
    verts = []     # [pos, normal, uv, colour(4), bones(4), weights(4)]
    idx_by_slot = {}
    merged = {}
    tex_dir = args[args.index('--textures') + 1] if '--textures' in args else None
    tex_size = int(args[args.index('--tex-size') + 1]) if '--tex-size' in args else 1024
    slots = {}      # texture file (full path) -> slot
    for mid in mesh_models:
        geom, V, tris = read_geometry(scene, mid)
        weights, bind = skins[mid]
        # a skinned mesh is bound in the skin's own frame: bring it back into the scene (rigid and static meshes already are)
        M = scene.world(mid)
        mats = scene.children_of(mid, 'Material')
        infos = [material_info(scene, m) for m in mats] or [([0.8, 0.8, 0.8], False)]
        for ai, a_ in enumerate(args):
            if a_ == '--colour':       # --colour materialName r,g,b : replaces that material's colour
                cname, cval = args[ai + 1].split('=')
                for mi, m_ in enumerate(mats):
                    if name_of(m_) == cname and mi < len(infos): infos[mi] = ([float(x) for x in cval.split(',')], infos[mi][1])
        # which texture slot (or none) each material of this mesh gets
        mat_slot = []
        for mi in range(max(len(mats), 1)):
            colour_, textured_ = infos[min(mi, len(infos) - 1)]
            slot_ = None
            if textured_:
                if tex_dir is None:
                    slot_ = 0
                else:
                    f_ = find_texture_file(tex_dir, material_texture_file(scene, mats[mi]) or '') if mi < len(mats) else None
                    if f_ is not None:
                        if f_ not in slots: slots[f_] = len(slots)
                        slot_ = slots[f_]
            mat_slot.append(slot_)
        # --transparent NAMEPART=PERCENT : a material whose name contains NAMEPART is drawn see-through (PERCENT = how opaque, 1..99)
        mat_opq = []
        for mi in range(max(len(mats), 1)):
            q = 0
            mname = name_of(mats[mi]) if mi < len(mats) else ''
            for ai, a_ in enumerate(args):
                if a_ == '--transparent':
                    part, pct = args[ai + 1].split('=')
                    if part.lower() in mname.lower(): q = int(pct); break
            mat_opq.append(q)
        # --material NAMEPART=REFLECT,METAL : a material whose name contains NAMEPART reflects the sky (REFLECT = percent reflected looking straight
        # at it; more at a glancing angle) and METAL = percent of the reflection that takes the surface's own colour (metallic paint)
        mat_refl = []
        for mi in range(max(len(mats), 1)):
            rf = (0, 0)
            mname = name_of(mats[mi]) if mi < len(mats) else ''
            for ai, a_ in enumerate(args):
                if a_ == '--material':
                    part, vals = args[ai + 1].split('=')
                    if part.lower() in mname.lower():
                        rf = tuple(int(x) for x in vals.split(',')); break
            mat_refl.append(rf)
        for tri in tris:
            slot = tri[3]
            colour, textured = infos[min(slot, len(infos) - 1)]
            tslot = mat_slot[min(slot, len(mat_slot) - 1)]
            textured = tslot is not None
            for (vi, n, uv) in tri[:3]:
                p = (M @ np.array([V[vi * 3], V[vi * 3 + 1], V[vi * 3 + 2], 1.0]))[:3]
                nn = M[:3, :3] @ np.array(n)
                nn = nn / (np.linalg.norm(nn) or 1)
                bw = sorted(weights.get(vi, []), key=lambda x: -x[1])[:4] if skinned else []
                tot = sum(w for _, w in bw) or 1.0
                bi = [b for b, _ in bw] + [0] * (4 - len(bw))
                wv = [w / tot for _, w in bw] + [0.0] * (4 - len(bw))
                if skinned and mid in rigid_bone: bi, wv = [rigid_bone[mid], 0, 0, 0], [1.0, 0, 0, 0]
                elif skinned and not bw: bi, wv = [0, 0, 0, 0], [1.0, 0, 0, 0]
                entry = [p, nn, uv, (1, 1, 1, 1) if textured else (colour[0], colour[1], colour[2], 0), bi, wv]
                key = (tuple(round(float(x), 4) for x in p), tuple(round(float(x), 3) for x in nn), (round(uv[0], 5), round(uv[1], 5)),
                       tuple(round(float(x), 4) for x in entry[3]), tuple(bi), tuple(round(x, 3) for x in wv))
                at = merged.get(key)
                if at is None:
                    at = len(verts); merged[key] = at; verts.append(entry)
                mi_ = min(slot, len(mat_opq) - 1)
                idx_by_slot.setdefault((mat_opq[mi_], mat_refl[mi_][0], mat_refl[mi_][1], tslot if tslot is not None else 0), []).append(at)
    idx = []
    submeshes = []
    # a run's third word: texture slot (bits 0-7) | opacity percent (8-14; 0 = opaque) | reflectivity percent (15-21) | metallic percent (22-28)
    for sl in sorted(idx_by_slot):
        submeshes.append((len(idx), len(idx_by_slot[sl]), sl[3] | (sl[0] << 8) | (sl[1] << 15) | (sl[2] << 22)))
        idx.extend(idx_by_slot[sl])
    if len(verts) > 65535: raise Exception('more than 65535 vertices')

    P = np.array([v[0] for v in verts])
    # ---- normalisation: scale, centre, ground, facing
    yaw = 0.0
    if skinned:
        pass     # skinned models face +z as exported unless --yaw says otherwise
    elif long_axis:
        ext = P.max(axis=0) - P.min(axis=0)
        yaw = 0.0 if ext[2] >= ext[0] else math.pi / 2
    if '--yaw' in args: yaw = math.radians(float(args[args.index('--yaw') + 1]))
    c, s = math.cos(-yaw), math.sin(-yaw)
    R = np.array([[c, 0, s, 0], [0, 1, 0, 0], [-s, 0, c, 0], [0, 0, 0, 1.0]])
    Pr = (R[:3, :3] @ P.T).T
    roll = 0.0
    if '--auto-roll' in args:
        # a model that was exported tilted: the roll about the long axis (z) that makes its cross-section's bounding box smallest
        best = None
        for deg in np.arange(-90, 90.5, 0.5):
            a_ = math.radians(deg)
            x2 = Pr[:, 0] * math.cos(a_) - Pr[:, 1] * math.sin(a_)
            y2 = Pr[:, 0] * math.sin(a_) + Pr[:, 1] * math.cos(a_)
            area = (x2.max() - x2.min()) * (y2.max() - y2.min())
            if best is None or area < best[0]: best = (area, deg)
        roll = best[1]
        print('auto roll', roll)
    if '--roll' in args: roll = float(args[args.index('--roll') + 1])
    if roll:
        a_ = math.radians(roll)
        Rz = np.array([[math.cos(a_), -math.sin(a_), 0, 0], [math.sin(a_), math.cos(a_), 0, 0], [0, 0, 1, 0], [0, 0, 0, 1.0]])
        R = Rz @ R
        Pr = (R[:3, :3] @ P.T).T
    ext = Pr.max(axis=0) - Pr.min(axis=0)
    length_arg = float(args[args.index('--length') + 1]) if '--length' in args else None
    k = (length_arg / max(ext[0], ext[2])) if length_arg else ((height / ext[1]) if height else 0.01)
    centre = (Pr.max(axis=0) + Pr.min(axis=0)) / 2
    Tn = scaling([k, k, k]) @ translate([-centre[0], -Pr.min(axis=0)[1], -centre[2]]) @ R
    Tn = Tn.copy()
    # (translate first, then scale: rebuild so that the ground ends up at y = 0)
    Tn = scaling([k, k, k]) @ translate([-centre[0], -Pr.min(axis=0)[1], -centre[2]]) @ R

    # ---- animation: one skinning matrix per bone per frame
    frames = []
    if skinned:
        stack = None
        if stack_name is not None:
            stack = [s for s in stacks if name_of(s) == stack_name][0]
        elif stacks:
            stack = stacks[0]
        curves = {}      # bone -> {'T'|'R'|'S': [curve x, y, z]}
        duration = 0.0
        if stack is not None:
            layers = [c for k2, c, p, _ in scene.links if p == stack.props[0] and c in scene.byid and scene.byid[c].name == 'AnimationLayer']
            for layer in layers:
                for node in scene.children_of(layer, 'AnimationCurveNode'):
                    target = [(p, pn) for k2, c, p, pn in scene.links if c == node.props[0] and p in scene.models]
                    if not target: continue
                    model_id, pname = target[0]
                    kind = {'Lcl Translation': 'T', 'Lcl Rotation': 'R', 'Lcl Scaling': 'S'}.get(pname)
                    if kind is None: continue
                    comps = [None, None, None]
                    for k2, c, p, pn in scene.links:
                        if p == node.props[0] and c in scene.byid and scene.byid[c].name == 'AnimationCurve':
                            axis = {'d|X': 0, 'd|Y': 1, 'd|Z': 2}.get(pn)
                            if axis is not None:
                                cv = scene.byid[c]
                                comps[axis] = (cv.first('KeyTime').props[0], cv.first('KeyValueFloat').props[0])
                    curves.setdefault(model_id, {})[kind] = comps
                    for comp in comps:
                        if comp: duration = max(duration, comp[0][-1] / KTIME)
        count = max(1, int(round(duration * fps))) if duration > 0 else 1
        def sample(comp, default, t):
            if comp is None: return default
            times = [x / KTIME for x in comp[0]]
            vals = comp[1]
            if len(times) == 1 or t <= times[0]: return vals[0]
            if t >= times[-1]: return vals[-1]
            lo = np.searchsorted(times, t) - 1
            f = (t - times[lo]) / (times[lo + 1] - times[lo])
            return vals[lo] + (vals[lo + 1] - vals[lo]) * f
        for fi in range(count):
            t = fi / fps
            overrides = {}
            for mid, kinds in curves.items():
                base = {'T': prop(scene.models[mid], 'Lcl Translation', [0, 0, 0]), 'R': prop(scene.models[mid], 'Lcl Rotation', [0, 0, 0]), 'S': prop(scene.models[mid], 'Lcl Scaling', [1, 1, 1])}
                o = {}
                for kind, comps in kinds.items():
                    o[kind] = [sample(comps[a], base[kind][a], t) for a in range(3)]
                overrides[mid] = o
            cache = {}
            mats = []
            for b in bones:
                skin = scene.world(b[1] if isinstance(b, tuple) else b, overrides, cache) @ np.linalg.inv(link_matrix[b])
                # applied to normalised bind positions: Tn * skin * Tn^-1
                mats.append(Tn @ skin @ np.linalg.inv(Tn))
            frames.append(mats)

    # ---- write
    Pn = (Tn @ np.hstack([P, np.ones((len(P), 1))]).T).T[:, :3]
    out_v = []
    for i, v in enumerate(verts):
        nn = R[:3, :3] @ v[1]
        out_v.append(list(Pn[i]) + list(nn / (np.linalg.norm(nn) or 1)) + list(v[2]) + list(v[3]))
    ext = Pn.max(axis=0) - Pn.min(axis=0)
    length = float(max(ext))
    with open(out, 'wb') as f:
        f.write(b'MDL3' + struct.pack('<IIfIIf', len(out_v), len(idx), length, len(bones), len(frames), fps))
        f.write(struct.pack('<I', len(submeshes)))
        for sm in submeshes: f.write(struct.pack('<III', *sm))
        for v in out_v: f.write(struct.pack('<12f', *v))
        if skinned:
            for v in verts:
                f.write(bytes(v[4]))
            for v in verts:
                w = [int(round(x * 255)) for x in v[5]]
                w[0] += 255 - sum(w)
                f.write(bytes(max(0, min(255, x)) for x in w))
        f.write(struct.pack('<%dH' % len(idx), *idx))
        for mats in frames:
            for m in mats:
                f.write(struct.pack('<12f', *m[:3, :].flatten()))
    if tex_dir is not None:
        import os
        from PIL import Image, ImageFile
        ImageFile.LOAD_TRUNCATED_IMAGES = True
        stem = os.path.splitext(out)[0]
        for path, slot in sorted(slots.items(), key=lambda kv: kv[1]):
            im = Image.open(path)
            im = im.convert('RGBA')
            # a texture with real transparency (glass, window frames) is flattened onto a dark glass colour, a plain one onto white
            alpha = np.array(im.getchannel('A'))
            transparent = float((alpha < 250).mean()) > 0.05
            bg = Image.new('RGBA', im.size, (40, 55, 70, 255) if transparent else (255, 255, 255, 255)); bg.alpha_composite(im); im = bg.convert('RGB')
            limit = tex_size
            stem_name = os.path.splitext(os.path.basename(path))[0].lower()
            for ai, a_ in enumerate(args):
                if a_ == '--tex-max' and args[ai + 1].split('=')[0].lower() == stem_name: limit = int(args[ai + 1].split('=')[1])
            scale = min(1.0, limit / float(max(im.size)))
            # sides are rounded to powers of two: feature level 9_x has no mipmapped / repeating non-power-of-two textures
            def pow2(v):
                return max(1, 1 << int(round(math.log(max(1.0, v), 2))))
            nw, nh = pow2(im.width * min(1.0, scale)), pow2(im.height * min(1.0, scale))
            if (nw, nh) != im.size: im = im.resize((nw, nh), Image.LANCZOS)
            target = '%s_%d.png' % (stem, slot)
            im.save(target, optimize=True)
            print('texture slot', slot, os.path.basename(path), '->', os.path.basename(target), im.size)
    print('written', out, len(out_v), 'vertices', len(idx) // 3, 'triangles,', len(bones), 'bones,', len(frames), 'frames, size', [round(x, 3) for x in ext], 'yaw', round(math.degrees(yaw), 1))


if __name__ == "__main__":
    main()
