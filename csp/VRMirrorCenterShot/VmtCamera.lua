local shot
local scene
local sharedHandle
local status = 'Waiting for Assetto Corsa scene…'
local lastError
local useTrackedHead = true
local cameraPosition, cameraLook, cameraUp
local headActive = false
local openVRMode = false
local useCameraExposure = false
local exposureScale = 1
local useOriginalLighting = true
local shadowMode = 'dedicated'
local interiorFallback = 'Smart Shadows settings unavailable'
local outputWidth, outputHeight = 1280, 720
local sizes = { [0]={1280,720}, {640,360}, {854,480}, {960,540}, {1600,900}, {1920,1080}, {2560,1440} }
local requestedSize, failedSize
local frameRateCap = 0
local customFovEnabled = false
local customFov = 40
local previewGamma = 2.2
local referenceGamma = 2
local previewWhitePoint = 1.3
local previewLcsAware = false
local lastShotTime = 0
local lastDiagnosticLog = 0
local shotFps = 0
local fpsWindowStart = 0
local fpsWindowFrames = 0
local runtimeFlags = {}
local sharedState
-- A saved Lua preference must never start a spectator render on its own.
local control, lastBeat, lastPulse
local nextProbe, controlEcho = 0, 0
local idleReason = 'Waiting for VR Mirror Tools'
local timeout = 1.5 -- six missed 250 ms updates
local function applyCamera(custom, fov, cap, lights)
  customFovEnabled, customFov, frameRateCap = custom, fov, cap
  if useOriginalLighting ~= lights then
    if shot then shot:setOriginalLighting(lights) end
    useOriginalLighting = lights
  end
end

local function pollCamera()
  local now = os.preciseClock()
  if not control and now >= nextProbe then
    nextProbe = now + 1
    local ok, result = pcall(function()
      return ac.readMemoryMappedFile('VMT_CSPControl_v1', { word = ac.StructItem.uint32() }, false)
    end)
    if ok then control = result end
  end
  local word = control and control.word or 0
  controlEcho = 0
  if math.floor(word / 16777216) ~= 0x56 then
    lastBeat, lastPulse = nil, nil
    idleReason = 'Waiting for VR Mirror Tools'
    return false
  end

  -- A mapped file can survive the writer. Require a changing heartbeat
  -- before allocating anything, including after a script reload.
  local beat = math.floor(word / 65536) % 32
  if lastBeat ~= nil and beat ~= lastBeat then lastPulse = now end
  lastBeat = beat
  if not lastPulse or now - lastPulse >= timeout then
    idleReason = 'Waiting for a live VMT connection'
    return false
  end

  local payload = word % 65536
  local fov, cap = payload % 128, math.floor(payload / 128) % 128
  if math.floor(payload / 16384) % 2 == 0 then
    idleReason = 'Paused by VMT. Select Assetto Corsa or Auto to resume.'
    return false
  end
  requestedSize = sizes[math.floor(word / 2097152) % 8]
  if not requestedSize or (fov ~= 0 and (fov < 40 or fov > 120)) or cap > 120 then
    idleReason = 'Invalid VMT camera settings'
    return false
  end
  applyCamera(fov ~= 0, fov, cap, payload >= 32768)
  controlEcho = payload
  return true
end

local diagnosticChecked = false
local diagnosticSceneReadyPending = false

-- Opt-in scene-layer comparison: separate offscreen shots, same camera pose.
local function captureSceneLayers(pos, look, up, fov, sim)
  local folder = ac.getFolder(ac.FolderID.ScriptConfig)
  local marker = folder .. '/vmt-scene-layers.request'
  if not io.fileExists(marker) or sim.frame < 300 then return end
  io.deleteFile(marker)
  local level = tonumber(sim.worldDetailLevel)
  if not level or level < 0 or level > 5 then
    ac.log('[VMT_LAYERS] FAILED: invalid runtime worldDetailLevel=' .. tostring(level))
    io.save(folder .. '/vmt-scene-layers.complete', 'invalid runtime worldDetailLevel')
    return
  end
  for _, mode in ipairs({
    { name = 'game-detail', layer = level },
    { name = 'maximum-detail', layer = 5 },
  }) do
    local temporary
    local ok, err = pcall(function()
      temporary = ac.GeometryShot(scene, vec2(outputWidth, outputHeight), 1, false,
        render.AntialiasingMode.YEBIS, render.TextureFormat.R16G16B16A16.Float, 0)
      temporary:setBestSceneShotQuality()
      temporary:setOriginalLighting(true)
      temporary:setMaxLayer(mode.layer)
      temporary:update(pos, look, up, fov)
      temporary:save(folder .. '/vmt-layer-' .. mode.name .. '.dds')
    end)
    if temporary then temporary:dispose() end
    ac.log(string.format('[VMT_LAYERS] frame=%d name=%s layer=%s success=%s error=%s',
      sim.frame, mode.name, tostring(mode.layer), tostring(ok), tostring(err)))
    if not ok then
      io.save(folder .. '/vmt-scene-layers.complete', 'capture failed: ' .. tostring(err))
      return
    end
  end
  io.save(folder .. '/vmt-scene-layers.complete', string.format('frame=%d gameDetail=%d', sim.frame, level))
end

-- Opt-in, one-shot comparison: only temporary offscreen shots are modified.
-- The marker is created by the diagnostic operator, not by normal app use.
local function captureRenderVariants(pos, look, up, fov, sim)
  local folder = ac.getFolder(ac.FolderID.ScriptConfig)
  local marker = folder .. '/vmt-render-variants.request'
  if diagnosticChecked or not io.fileExists(marker) or sim.frame < 300 then return end
  diagnosticChecked = true
  diagnosticSceneReadyPending = true
  io.deleteFile(marker)
  local modes = {
    { name = 'yebis-scene', aa = render.AntialiasingMode.YEBIS, original = true },
    { name = 'yebis-camera-exposure', aa = render.AntialiasingMode.YEBIS, original = true, exposure = sim.cameraExposure },
    { name = 'yebis-exposure-01', aa = render.AntialiasingMode.YEBIS, original = true, exposure = sim.cameraExposure * 0.01 },
    { name = 'yebis-exposure-10', aa = render.AntialiasingMode.YEBIS, original = true, exposure = sim.cameraExposure * 10 },
    { name = 'yebis-original-float', aa = render.AntialiasingMode.YEBIS, original = true, float = true },
    { name = 'no-aa-original', aa = render.AntialiasingMode.None, original = true },
    { name = 'no-aa-neutral', aa = render.AntialiasingMode.None, original = false },
    { name = 'no-aa-original-float', aa = render.AntialiasingMode.None, original = true, float = true },
    { name = 'no-aa-neutral-float', aa = render.AntialiasingMode.None, original = false, float = true },
    { name = 'float-original-main', aa = render.AntialiasingMode.None, original = true, float = true, shader = render.ShadersType.Main },
    { name = 'float-original-simplified-lit', aa = render.AntialiasingMode.None, original = true, float = true, shader = render.ShadersType.SimplifiedWithLights },
    { name = 'float-original-simplified', aa = render.AntialiasingMode.None, original = true, float = true, shader = render.ShadersType.Simplified },
  }
  for _, mode in ipairs(modes) do
    local temporary
    local ok, err = pcall(function()
      ac.log('[VMT_VARIANT_BEGIN] ' .. mode.name)
      if mode.name == 'yebis-original-float' then
        io.save(folder .. '/vmt-pp-float-mode.request', 'one-shot')
      end
      temporary = ac.GeometryShot(scene, vec2(outputWidth, outputHeight), 1, false,
        mode.aa, mode.float and render.TextureFormat.R16G16B16A16.Float or render.TextureFormat.R8G8B8A8.UNorm, 0)
      temporary:setBestSceneShotQuality()
      temporary:setOriginalLighting(mode.original)
      if mode.shader ~= nil then temporary:setShadersType(mode.shader) end
      if mode.exposure then temporary:setExposure(mode.exposure) end
      temporary:update(pos, look, up, fov)
      temporary:save(folder .. '/vmt-variant-' .. mode.name .. (mode.float and '.dds' or '.png'))
    end)
    if mode.name == 'yebis-original-float' then io.deleteFile(folder .. '/vmt-pp-float-mode.request') end
    if temporary then temporary:dispose() end
    ac.log('[VMT_VARIANT] ' .. mode.name .. ' ' .. (ok and 'saved' or ('FAILED: ' .. tostring(err))))
  end
  -- Default Weather FX's LCS pre-YEBIS step, tested offscreen only. This is
  -- not a general replacement for arbitrary weather styles or PP filters.
  local hdrShot, ppCanvas
  local ok, err = pcall(function()
    ac.log('[VMT_VARIANT_BEGIN] weather-linear-yebis')
    hdrShot = ac.GeometryShot(scene, vec2(outputWidth, outputHeight), 1, false,
      render.AntialiasingMode.None, render.TextureFormat.R16G16B16A16.Float, 0)
    hdrShot:setBestSceneShotQuality()
    hdrShot:setOriginalLighting(true)
    hdrShot:update(pos, look, up, fov)
    ppCanvas = ui.ExtraCanvas(vec2(outputWidth, outputHeight), 1,
      render.AntialiasingMode.YEBIS, render.TextureFormat.R8G8B8A8.UNorm)
    ppCanvas:updateWithShader({
      textures = { txSource = hdrShot },
      values = { gBrightness = 45 },
      shader = [[
        float4 main(PS_IN pin) {
          float3 c = max(txSource.SampleLevel(samLinear, pin.Tex, 0).rgb * gBrightness, 0);
          float3 lo = c * 12.92;
          float3 hi = 1.055 * pow(c, 1.0 / 2.4) - 0.055;
          return float4(lerp(lo, hi, step(0.0031308, c)), 1);
        }
      ]]
    })
    ppCanvas:applyAntialiasing()
    ppCanvas:save(folder .. '/vmt-variant-weather-linear-yebis.png')
  end)
  if ppCanvas then ppCanvas:dispose() end
  if hdrShot then hdrShot:dispose() end
  ac.log('[VMT_VARIANT] weather-linear-yebis ' .. (ok and 'saved' or ('FAILED: ' .. tostring(err))))
end

local sceneReadyDiagnostic = render.onSceneReady(function()
  if not diagnosticSceneReadyPending or not shot or not scene or not cameraPosition then return end
  diagnosticSceneReadyPending = false
  local folder = ac.getFolder(ac.FolderID.ScriptConfig)
  local sim = ac.getSim()
  local fov = customFovEnabled and customFov or sim.cameraFOV
  for _, mode in ipairs({
    { name = 'scene-ready-yebis', aa = render.AntialiasingMode.YEBIS },
    { name = 'scene-ready-float', aa = render.AntialiasingMode.None, float = true },
  }) do
    local temporary
    local ok, err = pcall(function()
      temporary = ac.GeometryShot(scene, vec2(outputWidth, outputHeight), 1, false,
        mode.aa, mode.float and render.TextureFormat.R16G16B16A16.Float or render.TextureFormat.R8G8B8A8.UNorm, 0)
      temporary:setBestSceneShotQuality()
      temporary:setOriginalLighting(true)
      temporary:update(cameraPosition, cameraLook, cameraUp, fov)
      temporary:save(folder .. '/vmt-variant-' .. mode.name .. (mode.float and '.dds' or '.png'))
    end)
    if temporary then temporary:dispose() end
    ac.log('[VMT_VARIANT] ' .. mode.name .. ' ' .. (ok and 'saved' or ('FAILED: ' .. tostring(err))))
  end
  io.save(folder .. '/vmt-render-variants.complete', 'scene-ready diagnostics finished')
end)

local function publishShot(frameIndex)
  if not sharedState then
    local ok, result = pcall(ac.writeMemoryMappedFile, 'VMT_CSPShot_v2', {
      _explicit = ac.StructItem.explicit(1, 1),
      magic = ac.StructItem.uint32(),
      version = ac.StructItem.uint32(),
      sequence = ac.StructItem.uint32(),
      width = ac.StructItem.uint32(),
      height = ac.StructItem.uint32(),
      format = ac.StructItem.uint32(),
      reserved = ac.StructItem.uint32(),
      reserved2 = ac.StructItem.uint32(),
      handle = ac.StructItem.uint64(),
      frameIndex = ac.StructItem.uint64(),
      gamma = ac.StructItem.float(),
      whitePoint = ac.StructItem.float(),
      lcsAware = ac.StructItem.uint32(),
      reserved3 = ac.StructItem.uint32(),
    }, true)
    if not ok then
      lastError = 'CSP shared-memory publication failed: ' .. tostring(result)
      return false
    end
    sharedState = result
  end

  local sequence = sharedState.sequence or 0
  if sequence % 2 ~= 0 then sequence = sequence + 1 end
  sharedState.sequence = sequence + 1
  sharedState.magic = 0x32534356 -- 'VCS2'
  sharedState.version = 2
  sharedState.width = outputWidth
  sharedState.height = outputHeight
  sharedState.format = 28 -- DXGI_FORMAT_R8G8B8A8_UNorm
  sharedState.reserved = 0
  sharedState.reserved2 = sharedHandle and math.floor(shotFps * 100 + 0.5) or 0
  sharedState.handle = sharedHandle or 0
  sharedState.frameIndex = math.floor(frameIndex or 0)
  sharedState.gamma = previewGamma
  sharedState.whitePoint = previewWhitePoint
  sharedState.lcsAware = previewLcsAware and 1 or 0
  sharedState.reserved3 = controlEcho
  sharedState.sequence = sequence + 2
  return true
end

local function stopShot()
  if shot then
    sharedHandle = nil
    publishShot(ac.getSim().frame)
    shot:dispose()
    shot = nil
  end
  diagnosticSceneReadyPending = false
  scene = nil
  lastShotTime = -math.huge
  shotFps = 0
  fpsWindowStart, fpsWindowFrames = 0, 0
  status = 'Spectator rendering disabled'
end

local function createShot(width, height)
  local replacement = ac.GeometryShot(
    scene,
    vec2(width, height),
    1,
    false,
    render.AntialiasingMode.YEBIS,
    -- Preserve the LCS scene's dark HDR values until Weather FX/YEBIS. CSP
    -- currently resolves the shared YEBIS output back to RGBA8.
    render.TextureFormat.R16G16B16A16.Float,
    render.TextureFlags.Shared
  )
  replacement:setName('VMT centered spectator scene')
  replacement:setBestSceneShotQuality()
  replacement:setShadersType(render.ShadersType.Main)
  replacement:setOriginalLighting(useOriginalLighting)
  if shadowMode ~= 'default' then
    local ok, err = pcall(function() replacement:setAlternativeShadowsSet(shadowMode) end)
    if not ok then
      if shot then
        replacement:dispose()
        error(err)
      end
      ac.log('[VMT] Falling back to default shadows: ' .. tostring(err))
      shadowMode = 'default'
    end
  end
  if useCameraExposure then
    replacement:setExposure(ac.getSim().cameraExposure * exposureScale)
  end

  local okHandle, handle = pcall(function() return replacement:sharedHandle(true) end)
  if not okHandle or not handle or handle == 0 then
    replacement:dispose()
    error('Could not share the new camera texture')
  end
  local oldShot = shot
  shot = replacement
  outputWidth, outputHeight = width, height
  sharedHandle = handle
  if oldShot then oldShot:dispose() end
  publishShot(ac.getSim().frame)
end

local function initialize()
  -- Read the merged CSP profile. GeometryShot does not expose which fallback
  -- branch (if any) the renderer selected for a particular draw.
  local ok, summary = pcall(function()
    local cfg = ac.INIConfig.cspModule(ac.CSPModuleID.SmartShadows)
    return string.format('Forced interior shadow settings: main=%d mirror=%d',
      cfg:get('WITHOUT_SHADOWS', 'SHADOWED_INTERIOR_MAIN', -1),
      cfg:get('WITHOUT_SHADOWS', 'SHADOWED_INTERIOR_MIRROR', -1))
  end)
  if ok then interiorFallback = summary end
  ac.log('[VMT_SHADOWS] ' .. interiorFallback)
  scene = ac.findNodes('sceneRoot:yes')
  if not scene or scene:empty() then
    status = 'CSP sceneRoot reference is empty'
    return false
  end

  createShot(requestedSize[1], requestedSize[2])
  status = 'Scene render ready'
  return true
end

local pendingRender = false
local function update()
  pendingRender = false
  if not pollCamera() then
    failedSize = nil
    if shot then stopShot() end
    return
  end
  if requestedSize ~= failedSize then failedSize = nil end
  if not shot then
    if failedSize then return end
    local ok, result = pcall(initialize)
    if not ok then
      lastError = tostring(result)
      failedSize = requestedSize
      status = 'Initialization failed'
      return
    end
    if not result then return end
  elseif not failedSize and (outputWidth ~= requestedSize[1] or outputHeight ~= requestedSize[2]) then
    local ok, err = pcall(createShot, requestedSize[1], requestedSize[2])
    if ok then
      status = 'Scene render ready'
    else
      failedSize = requestedSize
      lastError = tostring(err)
      status = 'Resize failed. Previous camera retained. Select another size to retry.'
      ac.log('[VMT] ' .. status .. ' ' .. lastError)
    end
  end

  pendingRender = true
end

-- CSP has refreshed the shadow cascades and reflections at this point.
-- Consume one request even if VR invokes the callback for multiple views.
local function renderSpectator()
  if not pendingRender or not shot then return end
  pendingRender = false
  local now = os.preciseClock()
  if frameRateCap > 0 and now - lastShotTime < 1 / frameRateCap then
    return
  end
  lastShotTime = now

  local ok, err = pcall(function()
    local sim = ac.getSim()
    local vr = ac.getVR()
    local conditions = sim.weatherConditions
    local temperatures = conditions and conditions.temperatures
    headActive = vr ~= nil and vr.headActive == true
    openVRMode = sim.isOpenVRMode == true
    runtimeFlags = {
      linearColorSpace = sim.isLinearColorSpaceActive == true,
      hdr = sim.isHDR == true,
      postProcessing = sim.isPostProcessingActive == true,
      vrConnected = sim.isVRConnected == true,
      msaaSamples = sim.msaaSamples or 1,
      acFps = sim.fps or 0,
      acFpsCapped = sim.fpsCapped or 0,
      cameraExposure = sim.cameraExposure or 0,
      exposureMultiplier = sim.exposureMultiplier or 1,
      weatherType = conditions and tostring(conditions.currentType) or 'unknown',
      rainIntensity = conditions and conditions.rainIntensity or 0,
      rainWetness = conditions and conditions.rainWetness or 0,
      ambientTemperature = temperatures and temperatures.ambient or sim.ambientTemperature or 0,
      roadTemperature = temperatures and temperatures.road or sim.roadTemperature or 0,
    }

    cameraPosition, cameraLook, cameraUp =
      sim.cameraPosition, sim.cameraLook, sim.cameraUp
    if useTrackedHead and headActive then
      local head = vr.headTransform
      cameraPosition = head:transformPoint(vec3(0, 0, 0))
      cameraLook = head:transformVector(vec3(0, 0, -1)):normalize()
      cameraUp = head:transformVector(vec3(0, 1, 0)):normalize()
    end
    if useCameraExposure then
      shot:setExposure(sim.cameraExposure * exposureScale)
    else
      shot:setExposure(nil)
    end
    local fov = customFovEnabled and customFov or sim.cameraFOV
    shot:update(cameraPosition, cameraLook, cameraUp, fov)
    publishShot(sim.frame)
    captureSceneLayers(cameraPosition, cameraLook, cameraUp, fov, sim)
    captureRenderVariants(cameraPosition, cameraLook, cameraUp, fov, sim)
  end)
  if not ok then
    lastError = tostring(err)
    status = 'Scene render failed'
  else
    fpsWindowFrames = fpsWindowFrames + 1
    local elapsed = now - fpsWindowStart
    if fpsWindowStart == 0 then
      fpsWindowStart = now
      fpsWindowFrames = 0
    elseif elapsed >= 1 then
      shotFps = fpsWindowFrames / elapsed
      fpsWindowStart = now
      fpsWindowFrames = 0
    end
    if now - lastDiagnosticLog >= 1 then
      local sim = ac.getSim()
      ac.log(string.format(
        '[VMT_DIAG] frame=%d pp=%s hdr=%s lcs=%s vr=%s openvr=%s ' ..
        'exp=%.3f expMult=%.3f weather=%s rain=%.3f wet=%.3f ' ..
        'air=%.2f road=%.2f shotFps=%.1f fpsCap=%.0f size=%dx%d fov=%.1f ' ..
        'origLight=%s shadowMode=%s expOverride=%s expScale=%.3f gamma=%.3f abGamma=%.3f whitePoint=%.3f lcsAware=%s',
        sim.frame, tostring(runtimeFlags.postProcessing), tostring(runtimeFlags.hdr),
        tostring(runtimeFlags.linearColorSpace), tostring(runtimeFlags.vrConnected),
        tostring(openVRMode), runtimeFlags.cameraExposure, runtimeFlags.exposureMultiplier,
        runtimeFlags.weatherType, runtimeFlags.rainIntensity, runtimeFlags.rainWetness,
        runtimeFlags.ambientTemperature, runtimeFlags.roadTemperature, shotFps, frameRateCap,
        outputWidth, outputHeight, customFovEnabled and customFov or sim.cameraFOV,
        tostring(useOriginalLighting), shadowMode, tostring(useCameraExposure), exposureScale,
        previewGamma, referenceGamma, previewWhitePoint, tostring(previewLcsAware)))
      lastDiagnosticLog = now
    end
  end
end

script.spectatorSceneReady = render.onSceneReady(renderSpectator)

local function drawWindow()
  ui.text('CSP GeometryShot — real scene render from one mono camera')
  if controlEcho == 0 then
    ui.text('Spectator camera off')
    ui.textWrapped(idleReason)
    return
  end
  ui.text(status)
  if not shot then
    if lastError then ui.textWrapped(lastError) end
    return
  end
  ui.text('Camera controls managed by VR Mirror Tools')
  if ui.checkbox('Use CSP tracked head transform', useTrackedHead) then
    useTrackedHead = not useTrackedHead
  end
  ui.text(string.format('OpenVR: %s  |  CSP head active: %s',
    tostring(openVRMode), tostring(headActive)))
  if ui.checkbox('Override YEBIS exposure with AC camera exposure', useCameraExposure) then
    useCameraExposure = not useCameraExposure
  end
  exposureScale = ui.slider('Exposure scale', exposureScale, 0.01, 2, '%.2fx')
  ui.text(string.format('AC camera exposure: %.3f  |  YEBIS override: %s',
    ac.getSim().cameraExposure, tostring(useCameraExposure)))
  ui.text(string.format('Original scene lighting: %s',
    tostring(useOriginalLighting)))
  ui.text('Spectator shadows (renders after shadow updates)')
  ui.textWrapped(interiorFallback)
  for _, mode in ipairs({ 'default', 'area', 'dedicated' }) do
    if ui.button((mode == shadowMode and '[x] ' or '[ ] ') .. mode .. ' shadows') then
      local oldMode = shadowMode
      shadowMode = mode
      local ok, err = pcall(createShot, outputWidth, outputHeight)
      if ok then
        status = 'Scene render ready; shadow mode: ' .. shadowMode
      else
        shadowMode = oldMode
        lastError = tostring(err)
        status = 'Shadow mode change failed; previous shot retained'
      end
    end
    if mode ~= 'dedicated' then ui.sameLine() end
  end
  ui.textWrapped('Area uses a basic map around the main camera; dedicated creates a separate shadow set and can be expensive. Neither changes headset eye targets.')
  ui.separator()
  ui.text('Render size controlled by VMT')
  ui.text(string.format('Camera FOV: %.1f°', customFovEnabled and customFov or ac.getSim().cameraFOV))
  ui.text(string.format('Output: %d×%d  |  render rate: %.1f / %.0f FPS cap',
    outputWidth, outputHeight, shotFps, frameRateCap))
  ui.separator()
  ui.text(string.format(
    'Live AC/CSP state: PP %s  |  HDR %s  |  LCS %s  |  VR connected %s',
    tostring(runtimeFlags.postProcessing == true),
    tostring(runtimeFlags.hdr == true),
    tostring(runtimeFlags.linearColorSpace == true),
    tostring(runtimeFlags.vrConnected == true)))
  ui.text(string.format(
    'AC window %s×%s  |  MSAA %sx  |  AC FPS %.1f  |  AC capped FPS %.1f',
    tostring(ac.getSim().windowWidth), tostring(ac.getSim().windowHeight),
    runtimeFlags.msaaSamples or 1, runtimeFlags.acFps or 0,
    runtimeFlags.acFpsCapped or 0))
  ui.text(string.format('Exposure %.3f  |  AC exposure multiplier %.3f',
    runtimeFlags.cameraExposure or 0, runtimeFlags.exposureMultiplier or 1))
  if lastError then ui.textWrapped(lastError) end
  if shot then
    local currentFov = customFovEnabled and customFov or ac.getSim().cameraFOV
    ui.text(string.format('Shot FOV: %.1f°  |  tracked pose: %s  |  shared handle: %s',
      currentFov, tostring(useTrackedHead and headActive), tostring(sharedHandle)))
    ui.text('Preview-only A/B test (does not modify the shared texture or HMD eyes)')
    previewGamma = ui.slider('Preview gamma', previewGamma, 0.4, 2.2, '%.2f')
    previewWhitePoint = ui.slider('Preview white point', previewWhitePoint, 0.25, 8, '%.2f')
    if ui.checkbox('Apply CSP LCS-aware conversion to preview', previewLcsAware) then
      previewLcsAware = not previewLcsAware
    end
    ui.text(string.format('A: gamma %.2f', previewGamma))
    ui.sameLine(430)
    ui.text(string.format('B: gamma %.2f', referenceGamma))
    ui.beginTonemapping()
    ui.image(shot, vec2(400, 225))
    ui.endTonemapping(previewGamma, previewWhitePoint, previewLcsAware)
    ui.sameLine(0, 8)
    ui.beginTonemapping()
    ui.image(shot, vec2(400, 225))
    ui.endTonemapping(referenceGamma, previewWhitePoint, previewLcsAware)
  end
end

return { update = update, drawWindow = drawWindow }
