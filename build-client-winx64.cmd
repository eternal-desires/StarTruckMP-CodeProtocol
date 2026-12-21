@rem Builds the plugin into the game's BepInEx folders, with the dedicated server bundled in
@rem plugins/StarTruckMP/server so players can host from the in-game menu (F1).
dotnet publish StarTruckMP.Client/StarTruckMP.Client.csproj ^
    -c Debug ^
    -r win-x64 ^
    -p:EnableWindowsTargeting=true ^
    -o "%StarTruckBepInEx%/plugins/StarTruckMP"

dotnet publish StarTruckMP.Server/StarTruckMP.Server.csproj ^
    -c Release ^
    -r win-x64 ^
    --self-contained ^
    -p:PublishSingleFile=true ^
    -p:EnableCompressionInSingleFile=true ^
    -p:IncludeNativeLibrariesForSelfExtract=true ^
    -o "%StarTruckBepInEx%/plugins/StarTruckMP/server"

dotnet publish StarTruckMP.Client/StarTruckMP.Client.csproj ^
    -c Debug ^
    -r win-x64 ^
    -p:EnableWindowsTargeting=true ^
    -o "%StarTruckBepInExSteam%/plugins/StarTruckMP"

dotnet publish StarTruckMP.Server/StarTruckMP.Server.csproj ^
    -c Release ^
    -r win-x64 ^
    --self-contained ^
    -p:PublishSingleFile=true ^
    -p:EnableCompressionInSingleFile=true ^
    -p:IncludeNativeLibrariesForSelfExtract=true ^
    -o "%StarTruckBepInExSteam%/plugins/StarTruckMP/server"
