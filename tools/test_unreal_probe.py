"""Run Lua control flow with doubles. No Unreal engine or native rendering."""
from pathlib import Path
from lupa import LuaRuntime

probe = (Path(__file__).resolve().parents[1] / "unreal/Mods/VMTProbe/Scripts/main.lua").read_text()
lua = LuaRuntime()
lua.execute(r"""
local function object(t)
    t.IsValid=function() return true end
    return t
end
local camera=object({GetCameraLocation=function()return {X=17,Y=1,Z=2} end,GetCameraRotation=function()return {Pitch=0,Yaw=8,Roll=0} end})
local playerPP={bOverride_BloomIntensity=true,BloomIntensity=1.7}
camera.CameraCachePrivate={POV={PostProcessSettings=playerPP,PostProcessBlendWeight=1}}
local component=object({PostProcessSettings={bOverride_BloomIntensity=false,BloomIntensity=1,
    bOverride_AutoExposureBias=false,AutoExposureBias=1},K2_GetComponentLocation=camera.GetCameraLocation,
    K2_GetComponentRotation=function() return facing end,CaptureScene=function(self)
    assert(not self.bCaptureEveryFrame and not self.bCaptureOnMovement and self.TextureTarget)
    assert((hud or self.FOVAngle==90) and self.CaptureSource==42)
    assert(self.TextureTarget.TargetGamma==(profile and 0 or 2.2))
    assert(self.PostProcessSettings.BloomIntensity==(profile and 0 or 1.7))
    assert(playerPP.BloomIntensity==1.7,"player settings mutated")
    if profile then assert(self.PostProcessSettings.AutoExposureBias==0.75) end
    if hud then assert(not owned.bOnlyOwnerSee and foreign.bOnlyOwnerSee) end
    draws=draws+1
    if fail then error("mock capture failure") end
end})
local actor=object({K2_SetActorLocation=function()end,CaptureComponent2D=component,K2_SetActorRotation=function(self,rot,teleport)
    assert(rot.Yaw==expectedYaw and teleport and not component.bCaptureEveryFrame)
    facing={Pitch=rot.Pitch,Yaw=rot.Yaw+(mismatch and 15 or 360),Roll=rot.Roll}
end,K2_DestroyActor=function() destroyed=destroyed+1 end})
local world=object({GetAddress=function()return 777 end,GetFullName=function() return "TestWorld" end,
    SpawnActor=function(self,class,pos,rot) assert(pos.X==17 and rot.Yaw==0)
        component.PostProcessSettings.bOverride_AutoExposureBias=false
        component.PostProcessSettings.AutoExposureBias=1
        return actor end})
local pawn=object({GetAddress=function()return 42 end})
function widget(id)
    return object({bOnlyOwnerSee=true,IsVisible=function()return true end,
        GetOwner=function()return object({GetAddress=function()return id end})end,
        SetOnlyOwnerSee=function(self,v) self.bOnlyOwnerSee=v end})
end
owned=widget(42);foreign=widget(43)
function FindAllOf()return {owned,foreign}end
package.loaded.UEHelpers={GetWorld=function()return world end,
    GetPlayerController=function()return object({PlayerCameraManager=camera,K2_GetPawn=function()return pawn end}) end}
local function name(v)return {ToString=function()return v end}end
function StaticFindObject(path)
    if path:match("HeadMountedDisplayFunctionLibrary") then
        return object({
            IsSpectatorScreenModeControllable=function()return true end,
            SetSpectatorScreenMode=function(_,v) mode=v end,
            SetSpectatorScreenTexture=function(_,v) texture=v end,
            IsHeadMountedDisplayEnabled=function() return tracking end,
            HasValidTrackingPosition=function() return tracked end,
            GetOrientationAndPosition=function(self,r,p)
                r.Pitch,r.Yaw,r.Roll=1,12,3
                p.X,p.Y,p.Z=1,2,3
            end,
            GetTrackingToWorldTransform=function() return 1 end
        })
    end
    return object({
        TransformLocation=function() transforms=transforms+1;return {X=545,Y=1,Z=2} end,
        TransformRotation=function() return {Pitch=5,Yaw=12,Roll=0} end,
        ForEachName=function(self,cb)cb(name("Enum::SCS_FinalColorLDR"),42);cb(name("RTF_RGBA8"),7)end,
        ForEachProperty=function(self,cb)
            for _,v in ipairs({"Width","Height","Format","ClearColor","bAutoGenerateMipMaps","bSupportUAVs"}) do
                cb({GetFName=function()return name(v)end})
            end
        end,
        CreateRenderTarget2D=function(self,w,x,y,f,c,mips,uav)
            assert(w==world and x==640 and y==360 and f==7 and mips==false and uav==false)
            return object({TargetGamma=0})
        end,
        ReleaseRenderTarget2D=function() released=released+1; if cleanupError then error("release") end end,
        ExportRenderTarget=function() exports=exports+1 end
    })
end
debug.getinfo=function()return {source="@C:/VMT/main.lua"}end
package.loadlib=function(_,name)
    assert(name=="vmt_listen")
    return function(v) local on=signal;signal=false;return on and v end
end
function LoopAsync(ms,f) if ms==250 then listener=f else interval=ms;loop=f end end
io.open=function(path)
    if path:match("request.txt$") then return {read=function()return lease end,close=function()end} end
    if path:match("status.txt$") then return {write=function(_,v) ack=v end,close=function()end} end
    if path:match("VMT%-Unreal%-last.txt$") then
        return {write=function(_,v) marker=v end,close=function()end}
    end
    if path:match("UnrealCamera.ini$") then
        if not profile then return nil end
        return {read=function()return "Gamma=0\nBloom=0\nBias=0.75\n"end,close=function()end}
    end
    return {read=function()return "\137PNG\r\n\26\n12345678\0\0\2\128\0\0\1\104"end,close=function()end}end
draws,destroyed,exports,now=0,0,0,100
local clock=0;os.clock=function()clock=clock+0.034;return clock end
os.time=function()return now end
os.getenv=function()return "mock" end
ModifierKey={CONTROL=1,SHIFT=2}; Key={F7=7,F8=8,F9=9,F10=10,F11=11}; keys={};released=0;expectedYaw=8
function RegisterKeyBind(k,m,f) keys[k]=f end
function ExecuteInGameThread(f) f() end
function print(msg) status=msg end
""")
lua.execute(probe)
lua.execute("""
assert(draws==0)
local request=keys[8]; request();request()
assert(draws==1 and destroyed==1 and exports==1 and status:find("verified"),status)
fail=true;now=110;request()
assert(released==2 and draws==2 and destroyed==2 and exports==1 and status:find("mock capture failure"),status)
profile=true;fail=false;now=120;expectedYaw=23;keys[9]()
assert(draws==3 and destroyed==3 and released==3 and exports==2,status)
tracking=true;tracked=true;transforms=0;keys[7]()
assert(transforms==1 and draws==3 and destroyed==3)
now=130;keys[9]()
assert(transforms==2 and draws==4 and released==4,"stale XR pose must not override player")
tracked=false;mismatch=true;now=140;keys[9]()
assert(draws==4 and released==5 and destroyed==5 and status:find("rotation mismatch"),status)
mismatch=false;expectedYaw=8;hud=true;now=150;keys[10]()
assert(draws==5 and owned.bOnlyOwnerSee and marker:find("150%-hud"),status)
fail=true;now=160;keys[10]()
assert(draws==6 and owned.bOnlyOwnerSee and marker:find("150%-hud"),status)
fail=false;tracking=true;tracked=true
listener();assert(draws==6)
for _,rate in ipairs({30}) do
    local before,still=draws,exports
    lease="abcd 1 1 "..rate.." 640 360"
    signal=true;listener()
    assert(interval==5,status)
    for i=2,5 do lease="abcd "..i.." 1 "..rate.." 640 360";loop() end
    assert(draws==before+3 and mode==6 and texture and owned.bOnlyOwnerSee and ack=="abcd 3 640 360 90",status)
    local previous=texture
    for _,f in ipairs({70,115,90}) do
        lease="abcd "..(f+100).." 1 30 640 360 "..f
        for i=1,3 do loop() end
        assert(texture==previous and ack:match(" "..f.."$"),ack)
    end
    for i=1,32 do if loop() then break end end
    assert(mode==2 and not texture and exports==still and ack=="abcd stopped" and owned.bOnlyOwnerSee,status)
end
local prevDraws,prevReleased,prevDestroyed=draws,released,destroyed
hud=false;cleanupError=true;now=170;keys[8]();now=180;keys[8]()
assert(draws==prevDraws+1 and released==prevReleased+1 and destroyed==prevDestroyed+1,"capture after cleanup failure")
""")
print("PASS mock only: automatic discovery, live FOV on the same texture, heartbeat expiry, mirror cleanup, local HUD restoration, marker, gamma, scalar inheritance, capture-only settings, idle, pose-only, stale XR transform, rotation verification, explicit capture, cooldown, cleanup on success and failure")
