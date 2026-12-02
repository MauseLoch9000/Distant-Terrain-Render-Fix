# Distant Terrain Render Fix
This is a clientside SE plugin that removes distant terrain flattening on all planets.
[Comparison:](screenshots/terraremakesurface.jpg)

![Surface of a 2500KM Earth](screenshots/terraremakesurface.jpg)

![2500KM Earthlike as seen from space](screenshots/earthlike.jpg)

Build on windows with .NET Framework MSbuild and Roslyn csc

```bat
msbuild "Distant Terrain Render Fix.csproj" /p:GameBin="D:\Game\Bin64" /p:HarmonyDll="D:\Loader\0Harmony.dll" /p:Compiler="D:\Roslyn\csc.exe" /p:FacadeDir="D:\Framework\Facades"
```

