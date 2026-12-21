"""Exercise the opt-in scene-layer capture with mocked CSP APIs."""
from pathlib import Path

from lupa import LuaRuntime

text = Path("csp/VRMirrorCenterShot/VmtCamera.lua").read_text(encoding="utf-8")
start = text.index("local function captureSceneLayers")
end = text.index("\n-- Opt-in, one-shot comparison", start)
code = text[start:end].replace("local function captureSceneLayers", "function captureSceneLayers", 1)
lua = LuaRuntime(unpack_returned_tuples=True)
lua.execute(r"""
files, saved, layers, disposed = {}, {}, {}, 0
io.fileExists = function(p) return files[p] == true end
io.deleteFile = function(p) files[p] = nil end
io.save = function(p, v) saved[p] = v end
ac = { FolderID = { ScriptConfig = 1 }, getFolder = function() return 'test' end,
       log = function() end }
vec2 = function(x, y) return {x=x, y=y} end
render = { AntialiasingMode = { YEBIS = 1 },
           TextureFormat = { R16G16B16A16 = { Float = 10 } } }
outputWidth, outputHeight, scene = 1280, 720, {}
ac.GeometryShot = function()
  return {
    setBestSceneShotQuality = function() end,
    setOriginalLighting = function() end,
    setMaxLayer = function(self, layer) table.insert(layers, layer) end,
    update = function() end,
    save = function(self, name) saved[name] = 'image' end,
    dispose = function() disposed = disposed + 1 end,
  }
end
""")
lua.execute(code)
lua.execute(r"""
captureSceneLayers({}, {}, {}, 40, {frame=350, worldDetailLevel=0})
assert(#layers == 0, 'capture ran without request')
files['test/vmt-scene-layers.request'] = true
captureSceneLayers({}, {}, {}, 40, {frame=299, worldDetailLevel=0})
assert(#layers == 0 and files['test/vmt-scene-layers.request'], 'early request consumed')
captureSceneLayers({}, {}, {}, 40, {frame=350, worldDetailLevel=0})
assert(layers[1] == 0 and layers[2] == 5 and #layers == 2, 'wrong layers')
assert(disposed == 2, 'temporary shots not disposed')
assert(saved['test/vmt-layer-game-detail.dds'] and saved['test/vmt-layer-maximum-detail.dds'])
assert(saved['test/vmt-scene-layers.complete'] == 'frame=350 gameDetail=0')
assert(not files['test/vmt-scene-layers.request'])
""")
print("PASS no capture without request; early request retained")
print("PASS same-frame requested layers 0 and 5; both shots saved and disposed")
