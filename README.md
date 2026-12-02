# Distant Terrain Render Fix

This is a clientside SE plugin that removes vanilla terrain flattening on all planets.

Build on windows with .NET Framework MSbuild and Roslyn csc

```bat
msbuild "Distant Terrain Render Fix.csproj" /p:GameBin="D:\Game\Bin64" /p:HarmonyDll="D:\Loader\0Harmony.dll" /p:Compiler="D:\Roslyn\csc.exe" /p:FacadeDir="D:\Framework\Facades"
```

