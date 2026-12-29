// ufbx as one file, for a shared library. CMake exports every function of a DLL by itself (WINDOWS_EXPORT_ALL_SYMBOLS) but no constant data: ufbx's constants (ufbx_axes_right_handed_y_up, ...) say it themselves.
#ifdef _WIN32
#define ufbx_abi_data extern __declspec(dllexport)
#endif
#include "ufbx.c"
