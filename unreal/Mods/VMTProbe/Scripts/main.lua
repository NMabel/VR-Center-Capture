-- VMT Unreal camera probe. On-demand only. No network or player pose writes.
local helpers = require("UEHelpers")
local busy, nextAllowed, blocked = false, 0, false
local function valid(obj, label)
    assert(obj and obj:IsValid(), label .. " unavailable")
    return obj
end
local function engine(name)
    return valid(StaticFindObject("/Script/Engine." .. name), name)
end
local function enum(typeName, member)
    local value
    engine(typeName):ForEachName(function(name, n)
        if name:ToString():match("([^:]+)$") == member then value = n; return true end
    end)
    return assert(value, member .. " unavailable")
end

local function describe(label,p,r)
    print(("[VMT] %s xyz=%.3f,%.3f,%.3f pitch=%.3f yaw=%.3f roll=%.3f\n")
        :format(label,p.X,p.Y,p.Z,r.Pitch,r.Yaw,r.Roll))
end

local function readXR(world)
    for _,module in ipairs({"HeadMountedDisplay","XRBase"}) do
        local obj=StaticFindObject("/Script/"..module..".Default__HeadMountedDisplayFunctionLibrary")
        if obj and obj:IsValid() then
            if not obj:IsHeadMountedDisplayEnabled() then return nil end
            print("[VMT] HMD enabled "..module.."\n")
            assert(obj:HasValidTrackingPosition(),"No positional tracking")
            local mathlib=engine("Default__KismetMathLibrary")
            local rot,pos={},{}
            obj:GetOrientationAndPosition(rot,pos)
            describe("tracking",pos,rot)
            local transform=obj:GetTrackingToWorldTransform(world)
            local xyz=mathlib:TransformLocation(transform,pos)
            local angles=mathlib:TransformRotation(transform,rot)
            describe("world HMD",xyz,angles)
            return xyz,angles
        end
    end
end

-- Use the game's evaluated camera as a single unit. A moving parent can
-- advance between XR's cached tracking transform and this camera sample.
-- Adding a second tracking-space pose would also double head motion.
local function cameraPose(world, camera)
    local p,r=camera:GetCameraLocation(),camera:GetCameraRotation()
    describe("player",p,r)
    local ok,h=pcall(readXR,world)
    if ok and h then
        local dist=math.sqrt((h.X-p.X)^2+(h.Y-p.Y)^2+(h.Z-p.Z)^2)
        print(("[VMT] XR versus player distance %.3f world units; using evaluated camera\n"):format(dist))
    else
        print("[VMT] Camera manager only: "..tostring(ok and "no active HMD library" or h).."\n")
    end
    return p,r
end

-- Compare forward and up vectors instead of Euler components, which can
-- wrap or take equivalent values near vertical flight.
local function basis(r)
    local p,y,b=math.rad(r.Pitch),math.rad(r.Yaw),math.rad(r.Roll)
    local cp,sp,cy,sy,cb,sb=math.cos(p),math.sin(p),math.cos(y),math.sin(y),math.cos(b),math.sin(b)
    return {cp*cy,cp*sy,sp,-cb*sp*cy-sb*sy,-cb*sp*sy+sb*cy,cb*cp}
end

local function align(actor,component,pos,view,quiet)
    -- SpawnActor's initial rotation can differ from the requested rotator.
    -- Set it via Unreal reflection after disabling automatic rendering.
    actor:K2_SetActorRotation(view,true)
    local actual,facing=component:K2_GetComponentLocation(),component:K2_GetComponentRotation()
    if not quiet then describe("component",actual,facing) end
    local a,b=basis(view),basis(facing)
    local err=0
    for i=1,6 do err=err+(a[i]-b[i])^2 end
    assert(err<0.00002,"Capture rotation mismatch")
    assert((actual.X-pos.X)^2+(actual.Y-pos.Y)^2+(actual.Z-pos.Z)^2<0.25,
        "Capture location mismatch")
end

-- Only scalar overrides are copied. Never alias the player's settings or
-- copy UE-owned arrays of blendables between objects.
local effects={
    Bloom={"BloomIntensity","LensFlareIntensity"},
    Blur={"MotionBlurAmount","DepthOfFieldScale"},
    AO={"AmbientOcclusionIntensity"},
    Reflections={"ScreenSpaceReflectionIntensity"},
    Grain={"GrainIntensity","FilmGrainIntensity","SceneFringeIntensity"}
}
local exposure={"AutoExposureBias","AutoExposureMinBrightness","AutoExposureMaxBrightness",
    "AutoExposureMethod","AutoExposureSpeedUp","AutoExposureSpeedDown","VignetteIntensity",
    "FilmSlope","FilmToe","FilmShoulder","FilmBlackClip","FilmWhiteClip",
    "WhiteTemp","WhiteTint"}
local function options()
    local o={}
    local path=os.getenv("LOCALAPPDATA")
    if not path then return o end
    local f=io.open(path.."/VRMirrorTools/UnrealCamera.ini","r")
    if f then
        local data=f:read(2048) or ""
        f:close()
        for key,value in data:gmatch("(%w+)=([%w%.%-]+)") do o[key]=value end
    end
    return o
end

local function applyVisuals(component,camera,o)
    local userBias=math.max(-5,math.min(5,tonumber(o.Bias) or 0))
    local source,weight
    if o.Match~="0" then
        local ok,pov=pcall(function() return camera.CameraCachePrivate.POV end)
        if ok and pov then
            source=pov.PostProcessSettings
            weight=pov.PostProcessBlendWeight
        end
    end
    local dst=component.PostProcessSettings
    local copied,disabled=0,0
    local function override(key,value)
        local flag="bOverride_"..key
        if dst[flag]==nil or dst[key]==nil then return false end
        dst[key]=value
        dst[flag]=true
        return dst[flag] and math.abs(dst[key]-value)<0.001
    end
    local function copy(key)
        if source and weight and weight>0 and source["bOverride_"..key] then
            local value=source[key]
            if type(value)=="number" and override(key,value) then copied=copied+1 end
        end
    end
    if source and weight and weight>0 then
        component.PostProcessBlendWeight=weight
        for _,key in ipairs(exposure) do pcall(copy,key) end
    end
    for group,keys in pairs(effects) do
        for _,key in ipairs(keys) do
            if o[group]=="0" then
                local ok,changed=pcall(override,key,0)
                if ok and changed then disabled=disabled+1 end
            else
                pcall(copy,key)
            end
        end
    end
    if userBias~=0 then
        local base=dst.bOverride_AutoExposureBias and dst.AutoExposureBias or 0
        assert(override("AutoExposureBias",base+userBias),"Exposure override unavailable")
    end
    print(("[VMT] Visuals weight=%s copied=%d disabled=%d bias=%.2f\n"):format(
        tostring(weight),copied,disabled,userBias))
end

-- Offline only. Keep all writes and the draw in one game-thread callback.
-- Restore before synchronous PNG export, including on a failed draw.
local function captureWithHud(controller,component,quiet,cache)
    local pawn=valid(controller:K2_GetPawn(),"Player pawn")
    local restored,changed=0,{}
    local ok,err=pcall(function()
        local widgets=cache and cache.pawn==pawn:GetAddress() and cache.widgets
        if not widgets then
            widgets={}
            local found=pcall(function()
                pawn:GetComponentsByClass(engine("WidgetComponent")):ForEach(function(_,v)
                    widgets[#widgets+1]=v:get()
                end)
            end)
            if not found or #widgets==0 then widgets=FindAllOf("WidgetComponent") or {} end
            if cache then
                local owned={}
                for _,w in ipairs(widgets) do
                    if w:IsValid() then
                        local owner=w:GetOwner()
                        if owner:IsValid() and owner:GetAddress()==pawn:GetAddress() then owned[#owned+1]=w end
                    end
                end
                widgets=owned
                cache.pawn=pawn:GetAddress()
                cache.widgets=owned
            end
        end
        for _,w in ipairs(widgets) do
            if w:IsValid() and w.bOnlyOwnerSee and w:IsVisible() then
                local owner=w:GetOwner()
                if owner:IsValid() and owner:GetAddress()==pawn:GetAddress() then
                    assert(#changed<32,"Too many player widgets")
                    changed[#changed+1]=w
                    w:SetOnlyOwnerSee(false)
                    assert(not w.bOnlyOwnerSee,"Widget visibility unchanged")
                end
            end
        end
        component:CaptureScene()
    end)
    for i=#changed,1,-1 do
        local w=changed[i]
        if pcall(function()
            if w:IsValid() then
                w:SetOnlyOwnerSee(true)
                assert(w.bOnlyOwnerSee,"Owner visibility not restored")
            end
        end) then restored=restored+1 end
    end
    if not quiet or restored~=#changed then print(("[VMT] HUD widgets restored %d/%d\n"):format(restored,#changed)) end
    if restored~=#changed then
        blocked=true
        error("HUD restoration failed. Restart the game.")
    end
    if not ok then error(err) end
end

local function createTarget(render,world,width,height)
        width,height=width or 640,height or 360
        local target
        local format = enum("ETextureRenderTargetFormat","RTF_RGBA8")
        -- UE versions differ in optional arguments. Inspect before calling.
        local fn = engine("KismetRenderingLibrary:CreateRenderTarget2D")
        local params = {}
        fn:ForEachProperty(function(prop) params[prop:GetFName():ToString()] = true end)
        assert(params.Width and params.Height and params.Format and params.ClearColor,
            "Unsupported render target signature")
        local clear = {R=0,G=0,B=0,A=1}
        if params.bSupportUAVs then
            target = render:CreateRenderTarget2D(world,width,height,format,clear,false,false)
        elseif params.bAutoGenerateMipMaps then
            target = render:CreateRenderTarget2D(world,width,height,format,clear,false)
        else
            target = render:CreateRenderTarget2D(world,width,height,format,clear)
        end
        valid(target,"Render target")
        return target
end
local function configure(component,target,camera,o,fov)
        component.CaptureSource = enum("ESceneCaptureSource","SCS_FinalColorLDR")
        component.FOVAngle = fov or 90
        -- Set the target's display gamma BEFORE Unreal tone maps and quantizes
        -- the LDR output. Later brightening cannot recover clipped shadows.
        if o.Gamma~="0" then
            local set=pcall(function()
                target.TargetGamma=2.2
                assert(math.abs(target.TargetGamma-2.2)<0.001)
            end)
            if not set then print("[VMT] Target gamma unavailable, using engine default\n") end
        end
        applyVisuals(component,camera,o)
        component.TextureTarget = target
end

local function snapshot(yawOffset,hud)
    yawOffset = yawOffset or 0
    local actor, component, target, render
    local ok, result = pcall(function()
        local folder = assert(os.getenv("TEMP"), "TEMP unavailable")
        local world = valid(helpers.GetWorld(), "World")
        local controller = valid(helpers.GetPlayerController(), "Player")
        local camera = valid(controller.PlayerCameraManager, "Camera manager")
        local pos, rot = cameraPose(world,camera)
        local view = {Pitch=rot.Pitch, Yaw=rot.Yaw+yawOffset, Roll=rot.Roll}
        local file = "VMT-Probe-" .. os.time() .. (hud and "-hud" or yawOffset==0 and "-view" or "-yaw") .. ".png"
        print(("[VMT] %s %s requested xyz=%.1f,%.1f,%.1f pitch=%.2f yaw=%.2f roll=%.2f\n")
            :format(file,world:GetFullName(),pos.X,pos.Y,pos.Z,view.Pitch,view.Yaw,view.Roll))
        render = engine("Default__KismetRenderingLibrary")
        local o=options()
        target=createTarget(render,world)
        actor = valid(world:SpawnActor(engine("SceneCapture2D"),pos,{Pitch=0,Yaw=0,Roll=0}),"Capture actor")
        component = valid(actor.CaptureComponent2D,"Capture component")
        component.bCaptureEveryFrame = false
        component.bCaptureOnMovement = false
        assert(not component.bCaptureEveryFrame and not component.bCaptureOnMovement,
            "Could not disable automatic capture")
        align(actor,component,pos,view)
        configure(component,target,camera,o)
        if hud then captureWithHud(controller,component) else component:CaptureScene() end
        render:ExportRenderTarget(world,target,folder,file)
        local image = assert(io.open(folder .. "/" .. file,"rb"),"No exported file")
        local header = image:read(24)
        image:close()
        assert(header and header:sub(1,8) == "\137PNG\r\n\26\n" and
            header:sub(17,24) == "\0\0\2\128\0\0\1\104","Unexpected PNG header")
        local marker=io.open(folder.."/VMT-Unreal-last.txt","w")
        if marker then marker:write(file);marker:close() end
        return "640x360 PNG header verified, check pixels in " .. folder .. "/" .. file
    end)
    local function cleanup(f)
        local cleaned, err = pcall(f)
        if not cleaned then
            blocked=true
            print("[VMT] Cleanup failed, capture disabled until restart: " .. tostring(err) .. "\n")
        end
    end
    cleanup(function() if actor and actor:IsValid() then actor:K2_DestroyActor() end end)
    cleanup(function()
        if target and target:IsValid() then render:ReleaseRenderTarget2D(target) end
    end)
    nextAllowed = os.time()+5
    busy = false
    print("[VMT] " .. (ok and "" or "Probe failed ") .. tostring(result) .. "\n")
end

local function request(yawOffset,hud)
    if blocked or busy or os.time() < nextAllowed then return end
    busy, nextAllowed = true, os.time()+5
    local ok, err = pcall(ExecuteInGameThread,function() snapshot(yawOffset,hud) end)
    if not ok then busy=false; print("[VMT] Scheduling failed " .. tostring(err) .. "\n") end
end
local function inspectPose()
    local ok,err=pcall(function()
        cameraPose(valid(helpers.GetWorld(),"World"),valid(helpers.GetPlayerController(),"Player").PlayerCameraManager)
    end)
    if not ok then print("[VMT] Pose unavailable "..tostring(err).."\n") end
end
RegisterKeyBind(Key.F7, {ModifierKey.CONTROL, ModifierKey.SHIFT}, function()
    if not busy then ExecuteInGameThread(inspectPose) end
end)
RegisterKeyBind(Key.F8, {ModifierKey.CONTROL, ModifierKey.SHIFT}, function() request(0) end)
RegisterKeyBind(Key.F9, {ModifierKey.CONTROL, ModifierKey.SHIFT}, function() request(15) end)
RegisterKeyBind(Key.F10, {ModifierKey.CONTROL, ModifierKey.SHIFT}, function() request(0,true) end)
print("[VMT] Camera ready. Ctrl+Shift+F7 pose, Ctrl+Shift+F8 view, Ctrl+Shift+F9 yaw test, F10 HUD, F11 stop live.\n")

-- Live mode is started by a process-specific event and leased by the desktop.
-- This callback runs only while armed. No readback or PNG encoding.
local folder=(os.getenv("TEMP") or "").."/VMT-Unreal-"
local function readLease()
    local f=io.open(folder.."request.txt","r")
    if not f then return end
    local s=f:read(100) or ""
    f:close()
    return s:match("^(%x+) (%d+) ([01]) (%d+) (%d+) (%d+) ?(%d*)$")
end
local function report(s)
    local f=io.open(folder.."status.txt","w")
    if f then f:write(s);f:close() end
end
local source=debug and debug.getinfo and debug.getinfo(1,"S").source or ""
local function startBridge(s)
    local dir=source:match("^@(%a:[/\\].*[/\\])")
    assert(dir and package.loadlib,"Native Lua modules unavailable: "..source)
    local dll=dir.."VmtUnrealBridge.dll"
    local begin=assert(package.loadlib(dll,"vmt_begin"))
    s.finish=assert(package.loadlib(dll,"vmt_end"))
    begin()
end
local session
local function shutdown(s,reason)
    if session~=s then return end
    session=nil
    local ok=true
    if s.finish then pcall(s.finish) end
    if s.active then
        ok=pcall(function() s.xr:SetSpectatorScreenMode(s.original) end)
        pcall(function() s.xr:SetSpectatorScreenTexture(nil) end)
    end
    if s.actor then pcall(function()if s.actor:IsValid() then s.actor:K2_DestroyActor() end end) end
    if s.target and ok then pcall(function()if s.target:IsValid() then s.render:ReleaseRenderTarget2D(s.target) end end) end
    busy=false
    print("[VMT] Live stopped "..tostring(reason).." frames="..s.frames.." mirror="..tostring(ok).."\n")
    pcall(report,s.id.." stopped")
end
local function validSize(w,h)
    return w and h and w>0 and h>0 and w<=8192 and h<=8192 and w*h<=16777216
end
local function resizeCamera(s,world,camera)
    local old=s.target
    -- Retain the actor, pose, HUD cache and session. Only replace the surface.
    if old and s.direct then
        s.finish()
        startBridge(s)
    end
    s.target=createTarget(s.render,world,s.width,s.height)
    configure(s.c,s.target,camera,options(),s.fov)
    s.appliedFov=math.floor(s.c.FOVAngle+0.5)
    if s.active then s.xr:SetSpectatorScreenTexture(s.target) end
    if old and old:IsValid() then s.render:ReleaseRenderTarget2D(old) end
    s.resize=false
    print(("[VMT] Camera target %dx%d\n"):format(s.width,s.height))
end
local function liveFrame(s)
    local world=valid(helpers.GetWorld(),"World")
    local player=valid(helpers.GetPlayerController(),"Player")
    local camera=valid(player.PlayerCameraManager,"Camera manager")
    local pos,rot=camera:GetCameraLocation(),camera:GetCameraRotation()
    if not s.actor then
        for _,module in ipairs({"HeadMountedDisplay","XRBase"}) do
            local x=StaticFindObject("/Script/"..module..".Default__HeadMountedDisplayFunctionLibrary")
            if x and x:IsValid() then s.xr=x;break end
        end
        assert(s.xr and s.xr:IsHeadMountedDisplayEnabled(),"No HMD")
        assert(s.direct or s.xr:IsSpectatorScreenModeControllable(),"Spectator screen unavailable")
        s.original=2
        pcall(function() local v=s.xr:GetSpectatorScreenMode();if type(v)=="number" then s.original=v end end)
        assert(s.direct or (s.original~=6 and s.original~=7),"Spectator texture already in use")
        s.world=world:GetAddress()
        s.actor=valid(world:SpawnActor(engine("SceneCapture2D"),pos,{Pitch=0,Yaw=0,Roll=0}),"Camera")
        s.c=valid(s.actor.CaptureComponent2D,"Component")
        s.c.bCaptureEveryFrame=false
        s.c.bCaptureOnMovement=false
        assert(not s.c.bCaptureEveryFrame and not s.c.bCaptureOnMovement,"Auto rendering enabled")
        s.render=engine("Default__KismetRenderingLibrary")
        resizeCamera(s,world,camera)
        return
    end
    assert(world:GetAddress()==s.world and s.actor:IsValid() and s.c:IsValid() and s.target:IsValid(),"Scene changed")
    assert(s.xr:IsHeadMountedDisplayEnabled(),"HMD disabled")
    if s.resize then resizeCamera(s,world,camera);return end
    if s.appliedFov~=s.fov then
        s.c.FOVAngle=s.fov
        s.appliedFov=math.floor(s.c.FOVAngle+0.5)
    end
    s.actor:K2_SetActorLocation(pos,false,{},true)
    align(s.actor,s.c,pos,{Pitch=rot.Pitch,Yaw=rot.Yaw,Roll=rot.Roll},true)
    if s.hud then captureWithHud(player,s.c,s.frames>0,s) else s.c:CaptureScene() end
    if not s.direct and not s.active then
        s.xr:SetSpectatorScreenTexture(s.target)
        s.active=true
        s.xr:SetSpectatorScreenMode(6)
        print("[VMT] Spectator texture active; previous mode "..s.original.."\n")
    end
    s.frames=s.frames+1
    if s.frames<=2 or s.frames%3==0 or not s.fast then report(s.id.." "..s.frames.." "..s.width.." "..s.height.." "..s.appliedFov) end
end
local function cameraFov(value)
    return math.max(50,math.min(140,tonumber(value) or 90))
end
local function arm()
    if session then session.stop=true;return end
    if busy or blocked then return end
    local id,sequence,hud,rate,w,h,fov=readLease()
    w,h=tonumber(w),tonumber(h)
    if not validSize(w,h) then return end
    if not id then print("[VMT] Start Unreal live in VMT first\n");return end
    local s={id=id,last=sequence,hud=hud=="1",frames=0,
        width=w,height=h,fov=cameraFov(fov),lastChange=os.clock()}
    s.direct=id:sub(1,1)=="d"
    if s.direct then
        local ok,err=pcall(startBridge,s)
        if not ok then print("[VMT] Direct error "..tostring(err).."\n");report(id.." stopped");return end
    end
    s.fast=tonumber(rate)>10
    session=s
    busy=true
    print(("[VMT] Live armed %dx%d cap=%s\n"):format(s.width,s.height,rate))
    local due=os.clock()
    local nextCheck=due
    LoopAsync(5,function()
        if session~=s then return true end
        if s.pending then return false end
        local now=os.clock()
        if now>=nextCheck then
            nextCheck=now+0.05
            local token,tick,_,cap,width,height,fov=readLease()
            if token and token~=id then s.stop=true end
            if token==id and tick~=s.last then
                s.lastChange=now
                s.last=tick
                rate=cap
                s.fov=cameraFov(fov)
                width,height=tonumber(width),tonumber(height)
                if validSize(width,height) and (width~=s.width or height~=s.height) then
                    s.width,s.height=width,height
                    s.resize=true
                end
            end
        end
        local age=now-s.lastChange
        if not s.stop and age<0.8 then
            if now<due or age>0.25 then return false end
            local interval=1/math.max(5,math.min(120,tonumber(rate)))
            due=math.max(due+interval,now+interval/2)
        end
        s.pending=true
        ExecuteInGameThread(function()
            if session~=s then return end
            if s.stop or age>=0.8 or blocked then shutdown(s,"lease ended");return end
            local ok,err=pcall(liveFrame,s)
            if not ok then shutdown(s,err) end
            s.pending=false
        end)
        return false
    end)
end
RegisterKeyBind(Key.F11,{ModifierKey.CONTROL,ModifierKey.SHIFT},function()
    if session then session.stop=true end
end)

-- No game-thread work or file polling when idle.
local dir=source:match("^@(%a:[/\\].*[/\\])")
local listen=dir and package.loadlib and package.loadlib(dir.."VmtUnrealBridge.dll","vmt_listen")
if listen then
    listen(true)
    print("[VMT] Connect listener ready\n")
    LoopAsync(250,function()
        if not session and listen(true) then arm() end
        return false
    end)
else
    print("[VMT] Connection bridge unavailable. Snapshots only.\n")
end
