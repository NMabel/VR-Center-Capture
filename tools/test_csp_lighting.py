"""Run the production CSP app with simulated update and VR render events."""
from pathlib import Path

from lupa import LuaRuntime

source = (Path(__file__).resolve().parents[1] / "csp/VRMirrorCenterShot/VmtCamera.lua").read_text(encoding="utf8")
for supported in (True, False):
    lua = LuaRuntime()
    lua.globals().supported = supported
    lua.execute("""
    script, state, callbacks, count = {}, {}, {}, 0
    sim = {frame=1, cameraFOV=45}
    os.preciseClock = function() return 0.5 end
    io.fileExists = function() return false end
    vec2 = function() return {} end
    render = {ShadersType={Main=0}, AntialiasingMode={YEBIS=1},
      TextureFormat={R16G16B16A16={Float=1}}, TextureFlags={Shared=1},
      onSceneReady=function(f) table.insert(callbacks,f) return {} end}
    function ready() for _,f in ipairs(callbacks) do f() end end
    ac = {storage=function(t) settings=t return t end, getSim=function() return sim end,
      getVR=function() end, findNodes=function() return {empty=function() return false end} end,
      FolderID={}, getFolder=function() return 'test' end, log=function() end,
      StructItem=setmetatable({}, {__index=function() return function() end end}),
      writeMemoryMappedFile=function() return state end,
      GeometryShot=function() allocations=(allocations or 0)+1 assert(not failAllocation) return {
        setName=function() end, setBestSceneShotQuality=function() end,
        setShadersType=function(_,v) shader=v end, setOriginalLighting=function(_,v) lighting=v end,
        setAlternativeShadowsSet=function(_,v) mode=v assert(supported) end,
        setExposure=function() end, sharedHandle=function() return 42 end,
        update=function(_,p,_,_,fov) count=count+1 position=p renderedFov=fov end, dispose=function() disposed=true end
      } end}
    """)
    lua.execute("""
    ac.CSPModuleID = {SmartShadows='smart_shadows'}
    ac.INIConfig = {cspModule=function(id)
      assert(id=='smart_shadows')
      return {get=function(_,section,key,default)
        assert(section=='WITHOUT_SHADOWS')
        return ({SHADOWED_INTERIOR_MAIN=0, SHADOWED_INTERIOR_MIRROR=1})[key] or default
      end}
    end}
    ac.log=function(msg) if msg:find('VMT_SHADOWS') then readback=msg end end
    """)
    lua.globals().script.update = lua.execute(source).update
    lua.execute("""
    local clock=0
    os.preciseClock=function() return clock end
    script.update() ready()
    assert(not allocations and not state.handle)
    local remote={word=0x56FFC000}
    ac.readMemoryMappedFile=function(name)
      assert(name=='VMT_CSPControl_v1')
      return remote
    end
    clock=1
    script.update() ready()
    clock=4
    script.update() ready()
    assert(not allocations, 'stale control started camera')
    remote.word=0x5600C000
    script.update()
    assert(readback:find('main=0 mirror=1'))
    assert(count==0 and mode=='dedicated' and lighting and shader==0)
    sim.cameraPosition=123
    sim.frame=2
    ready()
    ready()
    assert(count==1 and position==123 and state.frameIndex==2 and state.handle==42)
    remote.word=0
    script.update() ready()
    assert(count==1 and disposed and state.handle==0 and state.reserved3==0)
    remote.word=0x56004F50
    script.update() ready()
    assert(count==1)
    remote.word=0x56014F50
    script.update() ready()
    assert(count==2 and renderedFov==80 and not lighting and state.reserved3==0x4F50)
    clock=4.01
    script.update() ready()
    assert(count==2)
    remote.word=0x56020000
    script.update() ready()
    assert(count==2 and state.handle==0)
    remote.word=0x5603C000
    script.update() ready()
    assert(count==3 and lighting and renderedFov==45 and state.handle==42)
    remote.word=0x56044F50
    clock=4.1
    script.update() ready()
    assert(count==4 and not lighting and renderedFov==80)
    clock=5.61
    script.update() ready()
    assert(count==4 and state.handle==0 and state.reserved3==0)
    clock=60
    script.update() ready()
    assert(count==4 and state.handle==0)
    remote.word=0x5605C000
    script.update() ready()
    assert(count==5 and lighting and renderedFov==45 and state.reserved3==0xC000)
    for id, size in ipairs({{640,360},{854,480},{960,540},{1600,900},{1920,1080},{2560,1440},{1280,720}}) do
      remote.word=0x5605C000 + id * 65536 + (id % 7) * 2097152
      script.update() ready()
      assert(state.width==size[1] and state.height==size[2])
      local n=allocations
      script.update() ready()
      assert(n==allocations)
    end
    clock=61.1
    remote.word=0x560DC000
    script.update() ready()
    script.update() ready()
    assert(state.reserved2>0, 'missing camera FPS telemetry')
    failAllocation=true
    remote.word=0x562DC000
    script.update() ready()
    local n=allocations
    script.update() ready()
    assert(n==allocations and state.width==1280 and state.handle==42)
    """)
    print("PASS scene-ready spectator, dedicated supported =", supported)

# Exercise the installed entry points together, with AC session storage mocked.
from types import SimpleNamespace
import runpy
import sys
root = Path(__file__).resolve().parents[1] / "csp"
session = {}
sys.modules["ac"] = SimpleNamespace(ext_storeLua=session.__setitem__)
bridge = runpy.run_path(str(root / "python/VMT_Camera/VMT_Camera.py"))
loader = LuaRuntime()
loader.globals().lookup = session.get
loader.execute("""
script, clock, loads = {}, 0, 0
ac={load=function(k) return lookup(k) end}
os.preciseClock=function() return clock end
require=function(name)
  assert(name=='VmtCamera')
  loads=loads+1
  return {update=function() end}
end
""")
loader.execute((root/'VRMirrorCenterShot/VRMirrorCenterShot.lua').read_text())
loader.execute('script.update() clock=10 script.update() assert(loads==0)')
bridge['acMain']('test')
loader.execute('clock=11 script.update() script.update() assert(loads==1)')
bridge['acShutdown']()
assert session['VMT.Camera.Enabled']=='0'
print('PASS Python activation and deferred camera loading')
