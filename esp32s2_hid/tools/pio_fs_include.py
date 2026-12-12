# PlatformIO pre-script: the framework USB library includes "FS.h" (its USBMSCFS
# host class) but the dependency finder does not give it the FS include path.
# Adding it with ${platformio.packages_dir} in build_flags loses the backslashes on
# Windows, so it is added here with a proper path.
import os

Import("env")  # noqa: F821  (provided by PlatformIO)

fw = env.PioPlatform().get_package_dir("framework-arduinoespressif32")  # noqa: F821
env.Append(CPPPATH=[os.path.join(fw, "libraries", "FS", "src")])  # noqa: F821
