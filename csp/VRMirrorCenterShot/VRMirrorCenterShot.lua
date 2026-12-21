-- Python apps and CSP can start in either order. Do not load the renderer
-- or register any scene callbacks until the Python companion opts in.
local camera
local nextCheck = 0
function script.update()
  if not camera then
    local now = os.preciseClock()
    if now < nextCheck then return end
    nextCheck = now + 1
    if tostring(ac.load('VMT.Camera.Enabled')) ~= '1' then return end
    camera = require('VmtCamera')
  end
  camera.update()
end

function windowMain()
  if camera then
    camera.drawWindow()
  else
    ui.textWrapped('Camera inactive. Enable VMT_Camera in Content Manager > Settings > Assetto Corsa > Python Apps and restart the driving session.')
  end
end
