# PS5 Studio

PS5 Studio copies your saved PS5 screenshots and clips to a Windows PC over your home network. It lists the console's Media Gallery folders and downloads the original files without converting them.

## Download

Download `PS5Studio-win-x64.zip` from the latest GitHub Release, extract it, and open `PS5Studio.exe`.

## What you need

- A Windows 10 or 11 PC.
- Your PS5 and PC on the same trusted home network.
- An FTP service such as ftpsrv already running on the PS5. PS5 Studio does not install or start console software.

## Use

1. Start the FTP service on the PS5 and note its local IP and port.
2. Open PS5 Studio, enter the IP and port, and choose **Test connection**.
3. Choose **Refresh gallery**. Recent captures from the last 24 hours are shown by default; uncheck that filter to include older captures.
4. Select clips or screenshots and choose **Download selected**. Files are saved to the folder shown in **Save to**.

PS5 Studio lists `/user/av_contents/video` and `/user/av_contents/photo`. It only lists and downloads; it does not delete or upload console files. Hide and Restore only change the local app's list.

## Build from source

Install the .NET 9 SDK on Windows, then run:

```powershell
dotnet publish windows/PS5Studio.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish
```

## Network and privacy

The app connects directly to the IP and port you enter. FTP is unencrypted, so use it only on a trusted local network. PS5 Studio has no account, cloud service, or analytics.

## Compatibility

The FTP server and its permissions determine whether the PS5 folders are visible. We have verified a local FTP listing with ftpsrv, but do not claim that every firmware, FTP payload, or console setup works.

