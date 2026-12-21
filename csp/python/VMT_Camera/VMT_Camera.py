"""Content Manager activation switch for the VMT spectator camera."""
import ac


def acMain(ac_version):
    ac.ext_storeLua("VMT.Camera.Enabled", "1")
    return "VMT Camera"


def acShutdown():
    ac.ext_storeLua("VMT.Camera.Enabled", "0")
