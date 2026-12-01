using System;
using System.IO;
using System.Linq;
using System.Drawing;
using System.Threading;
using System.Globalization;
using System.Drawing.Imaging;
using System.Collections.Generic;
using System.Runtime.InteropServices;

using static EDSDKLib.EDSDK;

namespace EDSDK.NET
{
    /// <summary>
    /// Handles the Canon SDK
    /// </summary>
    public class SDKHandler : IDisposable
    {
        #region Variables

        /// <summary>
        /// The used camera
        /// </summary>
        public Camera MainCamera { get; private set; }
        /// <summary>
        /// States if a session with the MainCamera is opened
        /// </summary>
        public bool CameraSessionOpen { get; private set; }
        /// <summary>
        /// States if the live view is on or not
        /// </summary>
        public bool IsLiveViewOn { get; private set; }
        /// <summary>
        /// States if camera is recording or not
        /// </summary>
        public bool IsFilming { get; private set; }
        /// <summary>
        /// Directory to where photos will be saved
        /// </summary>
        public string ImageSaveDirectory { get; set; }
        /// <summary>
        /// The focus and zoom border rectangle for live view (set after first use of live view)
        /// </summary>
        public EdsRect Evf_ZoomRect { get; private set; }
        /// <summary>
        /// The focus and zoom border position of the live view (set after first use of live view)
        /// </summary>
        public EdsPoint Evf_ZoomPosition { get; private set; }
        /// <summary>
        /// The cropping position of the enlarged live view image (set after first use of live view)
        /// </summary>
        public EdsPoint Evf_ImagePosition { get; private set; }
        /// <summary>
        /// The live view coordinate system (set after first use of live view)
        /// </summary>
        public EdsSize Evf_CoordinateSystem { get; private set; }
        /// <summary>
        /// States if the Evf_CoordinateSystem is already set
        /// </summary>
        public bool IsCoordSystemSet = false;
        /// <summary>
        /// Handles errors that happen with the SDK
        /// </summary>
        public uint Error
        {
            get { return EDS_ERR_OK; }
            set
            {
                if (value != EDS_ERR_OK)
                {
                    throw new SDKException(value);
                }
            }
        }


        /// <summary>
        /// States if a finished video should be downloaded from the camera
        /// </summary>
        private bool DownloadVideo;
        /// <summary>
        /// For video recording, SaveTo has to be set to Camera. This is to store the previous setting until after the filming.
        /// </summary>
        private uint PrevSaveTo;
        /// <summary>
        /// The thread on which the live view images will get downloaded continuously
        /// </summary>
        private Thread LVThread;
        /// <summary>
        /// If true, the live view will be shut off completely. If false, live view will go back to the camera.
        /// </summary>
        private bool LVoff;

        // Live-view counters (frames, "not ready" answers) since the current live
        // view started — read by the caller for its log.
        private long _evfFrames, _evfNotReady, _evfStartTicks, _evfDupStarts;

        // One live-view loop at a time. The camera can report Evf_OutputDevice more
        // than once while live view is on, and each report used to start another
        // DownloadEvf thread: two loops fighting over the SDK lock, and CloseSession
        // joining only the newest (QBooth Client Logs 01-12-2026: two DownloadEvf
        // threads in a 750D dump). Both fields are guarded by _lvStateLock; the loop
        // checks IsLiveViewOn under it too, so "still running" is never stale.
        private readonly object _lvStateLock = new object();
        private bool _lvLoopRunning;
        private int _lvGeneration;

        /// <summary>Live-view counters since the current live view started:
        /// frames delivered, "not ready" answers and seconds running. For the
        /// caller's log; safe to read from any thread.</summary>
        public string LiveViewStats
        {
            get
            {
                long start = Interlocked.Read(ref _evfStartTicks);
                double secs = start == 0 ? 0 : (System.Diagnostics.Stopwatch.GetTimestamp() - start) / (double)System.Diagnostics.Stopwatch.Frequency;
                long frames = Interlocked.Read(ref _evfFrames);
                long notReady = Interlocked.Read(ref _evfNotReady);
                long dups = Interlocked.Read(ref _evfDupStarts);
                string perSec = secs > 0.5 ? $" ({frames / secs:0.0} fps, {notReady / secs:0.0} not-ready/s)" : "";
                string dupText = dups > 0 ? $", {dups} second start(s) skipped" : "";
                return $"{frames} frames, {notReady} not-ready in {secs:0.0}s{perSec}{dupText}";
            }
        }

        #endregion

        #region Events

        #region SDK Events

        public event EdsCameraAddedHandler SDKCameraAddedEvent;
        public event EdsObjectEventHandler SDKObjectEvent;
        public event EdsProgressCallback SDKProgressCallbackEvent;
        public event EdsPropertyEventHandler SDKPropertyEvent;
        public event EdsStateEventHandler SDKStateEvent;

        #endregion

        #region Custom Events

        public delegate void CameraAddedHandler();
        public delegate void ProgressHandler(int Progress);
        public delegate void StreamUpdate(Stream img);
        public delegate void BitmapUpdate(Bitmap bmp);
        public delegate void ImageDownloadedHandler(string fileName);

        /// <summary>
        /// Fires if a camera is added
        /// </summary>
        public event CameraAddedHandler CameraAdded;
        /// <summary>
        /// Fires if any process reports progress
        /// </summary>
        public event ProgressHandler ProgressChanged;
        /// <summary>
        /// Fires if the live view image has been updated
        /// </summary>
        public event StreamUpdate LiveViewUpdated;
        /// <summary>
        /// If the camera is disconnected or shuts down, this event is fired
        /// </summary>
        public event EventHandler CameraHasShutdown;
        /// <summary>
        /// If an image is downloaded, this event fires with the downloaded image.
        /// </summary>
        public event BitmapUpdate ImageDownloaded;

        public event ImageDownloadedHandler ImageDownloadedWithFileName;

        public delegate void BackgroundErrorHandler(string operation, Exception ex);
        /// <summary>
        /// Fires when something fails on a thread the caller does not own: a
        /// download, a long-running camera command, the live view loop, or an SDK
        /// callback. Before this existed those exceptions either killed the process
        /// (download / command threads) or vanished without a trace (live view).
        /// <paramref name="operation"/> names what failed, e.g. "DownloadImageAndNotify".
        /// Fires on the failing thread.
        /// </summary>
        public event BackgroundErrorHandler BackgroundError;

        public delegate void StateEventHandler(uint inEvent, uint inParameter);
        /// <summary>
        /// Every camera state event (InternalError, CaptureError, WillSoonShutDown,
        /// Shutdown, ...), passed through so the caller can log them. Fires on the
        /// SDK callback thread.
        /// </summary>
        public event StateEventHandler StateChanged;

        #endregion

        #endregion

        #region Basic SDK and Session handling

        /// <summary>
        /// Initializes the SDK and adds events
        /// </summary>
        public SDKHandler()
        {
            //initialize SDK
            Error = EdsInitializeSDK();
            STAThread.Init();
            //subscribe to camera added event (the C# event and the SDK event)
            SDKCameraAddedEvent += new EdsCameraAddedHandler(SDKHandler_CameraAddedEvent);
            EdsSetCameraAddedHandler(SDKCameraAddedEvent, IntPtr.Zero);

            //subscribe to the camera events (for the C# events)
            SDKStateEvent += new EdsStateEventHandler(Camera_SDKStateEvent);
            SDKPropertyEvent += new EdsPropertyEventHandler(Camera_SDKPropertyEvent);
            SDKProgressCallbackEvent += new EdsProgressCallback(Camera_SDKProgressCallbackEvent);
            SDKObjectEvent += new EdsObjectEventHandler(Camera_SDKObjectEvent);
        }

        /// <summary>
        /// Get a list of all connected cameras
        /// </summary>
        /// <returns>The camera list</returns>
        public List<Camera> GetCameraList()
        {
            IntPtr camlist;
            //get list of cameras
            Error = EdsGetCameraList(out camlist);

            //get each camera from camlist
            int c;
            //get amount of connected cameras
            Error = EdsGetChildCount(camlist, out c);
            List<Camera> OutCamList = new List<Camera>();
            for (int i = 0; i < c; i++)
            {
                IntPtr cptr;
                //get pointer to camera at index i
                Error = EdsGetChildAtIndex(camlist, i, out cptr);
                OutCamList.Add(new Camera(cptr));
            }
            return OutCamList;
        }

        /// <summary>
        /// Opens a session with given camera
        /// </summary>
        /// <param name="newCamera">The camera which will be used</param>
        public void OpenSession(Camera newCamera)
        {
            if (CameraSessionOpen) CloseSession();
            if (newCamera != null)
            {
                MainCamera = newCamera;
                //open a session
                SendSDKCommand(delegate { Error = EdsOpenSession(MainCamera.Ref); });
                //subscribe to the camera events (for the SDK)
                EdsSetCameraStateEventHandler(MainCamera.Ref, StateEvent_All, SDKStateEvent, MainCamera.Ref);
                EdsSetObjectEventHandler(MainCamera.Ref, ObjectEvent_All, SDKObjectEvent, MainCamera.Ref);
                EdsSetPropertyEventHandler(MainCamera.Ref, PropertyEvent_All, SDKPropertyEvent, MainCamera.Ref);
                CameraSessionOpen = true;
            }
        }

        /// <summary>
        /// Closes the session with the current camera
        /// </summary>
        public void CloseSession()
        {
            if (CameraSessionOpen)
            {
                //if live view is still on, stop it and wait till the thread has stopped.
                //LVThread only exists once the camera answers the Evf_OutputDevice
                //property event, so a session closed right after StartLiveView has
                //IsLiveViewOn = true and no thread yet: the old unguarded Join threw
                //NullReferenceException here and skipped the rest of the close (event
                //handlers, EdsCloseSession, EdsRelease).
                if (IsLiveViewOn)
                {
                    StopLiveView();
                    LVThread?.Join(1000);
                }

                //Remove the event handler
                EdsSetCameraStateEventHandler(MainCamera.Ref, StateEvent_All, null, MainCamera.Ref);
                EdsSetObjectEventHandler(MainCamera.Ref, ObjectEvent_All, null, MainCamera.Ref);
                EdsSetPropertyEventHandler(MainCamera.Ref, PropertyEvent_All, null, MainCamera.Ref);

                //close session and release camera
                SendSDKCommand(delegate { Error = EdsCloseSession(MainCamera.Ref); });
                uint c = EdsRelease(MainCamera.Ref);
                CameraSessionOpen = false;
            }
        }

        /// <summary>
        /// Closes open session and terminates the SDK
        /// </summary>
        public void Dispose()
        {
            //close session. A failed close must not leave the SDK initialized and the
            //command thread running, so the rest always runs.
            try { CloseSession(); }
            finally
            {
                //terminate SDK
                try { Error = EdsTerminateSDK(); }
                finally
                {
                    //stop command execution thread
                    STAThread.Shutdown();
                }
            }
        }

        #endregion

        #region Eventhandling

        /// <summary>
        /// A new camera was plugged into the computer
        /// </summary>
        /// <param name="inContext">The pointer to the added camera</param>
        /// <returns>An EDSDK errorcode</returns>
        private uint SDKHandler_CameraAddedEvent(IntPtr inContext)
        {
            //Handle new camera here. Runs on a native SDK callback thread, like every
            //handler below: an exception escaping one unwinds through unmanaged code
            //and kills the process, so each is guarded and reported instead.
            try { if (CameraAdded != null) CameraAdded(); }
            catch (Exception ex) { RaiseBackgroundError("CameraAddedEvent", ex); }
            return EDS_ERR_OK;
        }

        /// <summary>
        /// An Objectevent fired
        /// </summary>
        /// <param name="inEvent">The ObjectEvent id</param>
        /// <param name="inRef">Pointer to the object</param>
        /// <param name="inContext"></param>
        /// <returns>An EDSDK errorcode</returns>
        private uint Camera_SDKObjectEvent(uint inEvent, IntPtr inRef, IntPtr inContext)
        {
            //handle object event here
            try
            {
                switch (inEvent)
                {
                    case ObjectEvent_All:
                        break;
                    case ObjectEvent_DirItemCancelTransferDT:
                        break;
                    case ObjectEvent_DirItemContentChanged:
                        break;
                    case ObjectEvent_DirItemCreated:
                        if (DownloadVideo) { DownloadImage(inRef, ImageSaveDirectory); DownloadVideo = false; }
                        break;
                    case ObjectEvent_DirItemInfoChanged:
                        break;
                    case ObjectEvent_DirItemRemoved:
                        break;
                    case ObjectEvent_DirItemRequestTransfer:
                        DownloadImage(inRef, ImageSaveDirectory);
                        break;
                    case ObjectEvent_DirItemRequestTransferDT:
                        break;
                    case ObjectEvent_FolderUpdateItems:
                        break;
                    case ObjectEvent_VolumeAdded:
                        break;
                    case ObjectEvent_VolumeInfoChanged:
                        break;
                    case ObjectEvent_VolumeRemoved:
                        break;
                    case ObjectEvent_VolumeUpdateItems:
                        break;
                }
            }
            catch (Exception ex) { RaiseBackgroundError("ObjectEvent", ex); }

            return EDS_ERR_OK;
        }

        /// <summary>
        /// A progress was made
        /// </summary>
        /// <param name="inPercent">Percent of progress</param>
        /// <param name="inContext">...</param>
        /// <param name="outCancel">Set true to cancel event</param>
        /// <returns>An EDSDK errorcode</returns>
        private uint Camera_SDKProgressCallbackEvent(uint inPercent, IntPtr inContext, ref bool outCancel)
        {
            //Handle progress here
            try { if (ProgressChanged != null) ProgressChanged((int)inPercent); }
            catch (Exception ex) { RaiseBackgroundError("ProgressCallback", ex); }
            return EDS_ERR_OK;
        }

        /// <summary>
        /// A property changed
        /// </summary>
        /// <param name="inEvent">The PropetyEvent ID</param>
        /// <param name="inPropertyID">The Property ID</param>
        /// <param name="inParameter">Event Parameter</param>
        /// <param name="inContext">...</param>
        /// <returns>An EDSDK errorcode</returns>
        private uint Camera_SDKPropertyEvent(uint inEvent, uint inPropertyID, uint inParameter, IntPtr inContext)
        {
            //Handle property event here
            switch (inEvent)
            {
                case PropertyEvent_All:
                    break;
                case PropertyEvent_PropertyChanged:
                    break;
                case PropertyEvent_PropertyDescChanged:
                    break;
            }

            switch (inPropertyID)
            {
                case PropID_AEBracket:
                    break;
                case PropID_AEMode:
                    break;
                case PropID_AEModeSelect:
                    break;
                case PropID_AFMode:
                    break;
                case PropID_Artist:
                    break;
                case PropID_AtCapture_Flag:
                    break;
                case PropID_Av:
                    break;
                case PropID_AvailableShots:
                    break;
                case PropID_BatteryLevel:
                    break;
                case PropID_BatteryQuality:
                    break;
                case PropID_BodyIDEx:
                    break;
                case PropID_Bracket:
                    break;
                case PropID_CFn:
                    break;
                case PropID_ClickWBPoint:
                    break;
                case PropID_ColorMatrix:
                    break;
                case PropID_ColorSaturation:
                    break;
                case PropID_ColorSpace:
                    break;
                case PropID_ColorTemperature:
                    break;
                case PropID_ColorTone:
                    break;
                case PropID_Contrast:
                    break;
                case PropID_Copyright:
                    break;
                case PropID_DateTime:
                    break;
                case PropID_DepthOfField:
                    break;
                case PropID_DigitalExposure:
                    break;
                case PropID_DriveMode:
                    break;
                case PropID_EFCompensation:
                    break;
                case PropID_Evf_AFMode:
                    break;
                case PropID_Evf_ColorTemperature:
                    break;
                case PropID_Evf_DepthOfFieldPreview:
                    break;
                case PropID_Evf_FocusAid:
                    break;
                case PropID_Evf_Histogram:
                    break;
                case PropID_Evf_HistogramStatus:
                    break;
                case PropID_Evf_ImagePosition:
                    break;
                case PropID_Evf_Mode:
                    break;
                case PropID_Evf_OutputDevice:
                    try { if (IsLiveViewOn == true) DownloadEvf(); }
                    catch (Exception ex) { RaiseBackgroundError("PropertyEvent", ex); }
                    break;
                case PropID_Evf_WhiteBalance:
                    break;
                case PropID_Evf_Zoom:
                    break;
                case PropID_Evf_ZoomPosition:
                    break;
                case PropID_ExposureCompensation:
                    break;
                case PropID_FEBracket:
                    break;
                case PropID_FilterEffect:
                    break;
                case PropID_FirmwareVersion:
                    break;
                case PropID_FlashCompensation:
                    break;
                case PropID_FlashMode:
                    break;
                case PropID_FlashOn:
                    break;
                case PropID_FocalLength:
                    break;
                case PropID_FocusInfo:
                    break;
                case PropID_GPSAltitude:
                    break;
                case PropID_GPSAltitudeRef:
                    break;
                case PropID_GPSDateStamp:
                    break;
                case PropID_GPSLatitude:
                    break;
                case PropID_GPSLatitudeRef:
                    break;
                case PropID_GPSLongitude:
                    break;
                case PropID_GPSLongitudeRef:
                    break;
                case PropID_GPSMapDatum:
                    break;
                case PropID_GPSSatellites:
                    break;
                case PropID_GPSStatus:
                    break;
                case PropID_GPSTimeStamp:
                    break;
                case PropID_GPSVersionID:
                    break;
                case PropID_HDDirectoryStructure:
                    break;
                case PropID_ICCProfile:
                    break;
                case PropID_ImageQuality:
                    break;
                case PropID_ISOBracket:
                    break;
                case PropID_ISOSpeed:
                    break;
                case PropID_JpegQuality:
                    break;
                case PropID_LensName:
                    break;
                case PropID_LensStatus:
                    break;
                case PropID_Linear:
                    break;
                case PropID_MakerName:
                    break;
                case PropID_MeteringMode:
                    break;
                case PropID_NoiseReduction:
                    break;
                case PropID_Orientation:
                    break;
                case PropID_OwnerName:
                    break;
                case PropID_ParameterSet:
                    break;
                case PropID_PhotoEffect:
                    break;
                case PropID_PictureStyle:
                    break;
                case PropID_PictureStyleCaption:
                    break;
                case PropID_PictureStyleDesc:
                    break;
                case PropID_ProductName:
                    break;
                case PropID_Record:
                    break;
                case PropID_RedEye:
                    break;
                case PropID_SaveTo:
                    break;
                case PropID_Sharpness:
                    break;
                case PropID_ToneCurve:
                    break;
                case PropID_ToningEffect:
                    break;
                case PropID_Tv:
                    break;
                case PropID_Unknown:
                    break;
                case PropID_WBCoeffs:
                    break;
                case PropID_WhiteBalance:
                    break;
                case PropID_WhiteBalanceBracket:
                    break;
                case PropID_WhiteBalanceShift:
                    break;
            }
            return EDS_ERR_OK;
        }

        /// <summary>
        /// The camera state changed
        /// </summary>
        /// <param name="inEvent">The StateEvent ID</param>
        /// <param name="inParameter">Parameter from this event</param>
        /// <param name="inContext">...</param>
        /// <returns>An EDSDK errorcode</returns>
        private uint Camera_SDKStateEvent(uint inEvent, uint inParameter, IntPtr inContext)
        {
            //Handle state event here.
            //NOTE: this runs on a native SDK callback thread. Anything that escapes
            //this method unwinds through unmanaged code and kills the process with no
            //first-chance handler, so the whole switch is guarded.
            try
            {
                if (StateChanged != null) StateChanged(inEvent, inParameter);

                switch (inEvent)
                {
                    case StateEvent_All:
                        break;
                    case StateEvent_AfResult:
                        break;
                    case StateEvent_BulbExposureTime:
                        break;
                    case StateEvent_CaptureError:
                        break;
                    case StateEvent_InternalError:
                        break;
                    case StateEvent_JobStatusChanged:
                        break;
                    case StateEvent_Shutdown:
                        CameraSessionOpen = false;
                        //Thread.Abort is unsupported on .NET 5+ (throws
                        //PlatformNotSupportedException). Flip the live view loop's own
                        //exit condition instead and wait for it, bounded.
                        IsLiveViewOn = false;
                        try { LVThread?.Join(1000); }
                        catch { }
                        if (CameraHasShutdown != null) CameraHasShutdown(this, new EventArgs());
                        break;
                    case StateEvent_ShutDownTimerUpdate:
                        break;
                    case StateEvent_WillSoonShutDown:
                        break;
                }
            }
            catch (Exception ex) { RaiseBackgroundError("StateEvent", ex); }
            return EDS_ERR_OK;
        }

        #endregion

        #region Camera commands

        #region Download data

        /// <summary>
        /// Downloads an image to given directory and fires ImageDownloadedWithFileName.
        /// The download runs on its own thread: a failure there fires BackgroundError
        /// ("DownloadImageAndNotify") instead of ImageDownloadedWithFileName.
        /// </summary>
        public void DownloadImageAndNotify(IntPtr ObjectPointer, string directory)
        {
            EdsDirectoryItemInfo dirInfo = GetItemInfoOrAbandon(ObjectPointer);
            string CurrentPhoto = Path.Combine(directory, dirInfo.szFileName);

            SendSDKCommand(delegate
            {
                DownloadToFile(ObjectPointer, CurrentPhoto);

                // Fire the event with the file name
                if (ImageDownloadedWithFileName != null)
                {
                    ImageDownloadedWithFileName(dirInfo.szFileName);
                }
            }, true, "DownloadImageAndNotify");
        }

        /// <summary>
        /// Downloads an image to given directory
        /// </summary>
        /// <param name="ObjectPointer">Pointer to the object. Get it from the SDKObjectEvent.</param>
        /// <param name="directory">Path to where the image will be saved to</param>
        public void DownloadImage(IntPtr ObjectPointer, string directory)
        {
            EdsDirectoryItemInfo dirInfo = GetItemInfoOrAbandon(ObjectPointer);
            string CurrentPhoto = Path.Combine(directory, dirInfo.szFileName);

            SendSDKCommand(delegate { DownloadToFile(ObjectPointer, CurrentPhoto); }, true, "DownloadImage");
        }

        /// <summary>
        /// Reads an object's directory info. If that fails the object is handed back
        /// to the camera (cancelled + released) before the error is rethrown, so a
        /// failed transfer request can't leave the camera waiting on it.
        /// </summary>
        private EdsDirectoryItemInfo GetItemInfoOrAbandon(IntPtr ObjectPointer)
        {
            EdsDirectoryItemInfo dirInfo;
            uint err = EdsGetDirectoryItemInfo(ObjectPointer, out dirInfo);
            if (err != EDS_ERR_OK)
            {
                AbandonTransfer(ObjectPointer);
                Error = err;
            }
            return dirInfo;
        }

        /// <summary>
        /// Downloads the object into a new file. On any failure the stream is still
        /// released (an unreleased stream keeps the half-written file open and
        /// locked) and the partial file is deleted; the error is rethrown.
        /// </summary>
        private void DownloadToFile(IntPtr ObjectPointer, string path)
        {
            IntPtr streamRef = IntPtr.Zero;
            bool downloaded = false;
            try
            {
                //create filestream to data
                uint err = EdsCreateFileStream(path, EdsFileCreateDisposition.CreateAlways, EdsAccess.ReadWrite, out streamRef);
                if (err != EDS_ERR_OK)
                {
                    //DownloadData never ran, so nothing completed the transfer
                    streamRef = IntPtr.Zero;
                    AbandonTransfer(ObjectPointer);
                    Error = err;
                }
                //download file
                lock (STAThread.ExecLock) { DownloadData(ObjectPointer, streamRef); }
                downloaded = true;
            }
            finally
            {
                //release stream
                if (streamRef != IntPtr.Zero) EdsRelease(streamRef);
                if (!downloaded)
                {
                    try { if (File.Exists(path)) File.Delete(path); }
                    catch { }
                }
            }
        }

        /// <summary>
        /// Gives up on a transfer the camera requested: cancel it and release the
        /// object. Best effort, return codes ignored — this only runs on a path that
        /// is already failing.
        /// </summary>
        private static void AbandonTransfer(IntPtr ObjectPointer)
        {
            try { EdsDownloadCancel(ObjectPointer); } catch { }
            try { EdsRelease(ObjectPointer); } catch { }
        }

        /// <summary>
        /// Downloads a jpg image from the camera into a Bitmap. Fires the ImageDownloaded event when done.
        /// </summary>
        /// <param name="ObjectPointer">Pointer to the object. Get it from the SDKObjectEvent.</param>
        public void DownloadImage(IntPtr ObjectPointer)
        {
            //get information about image
            EdsDirectoryItemInfo dirInfo = GetItemInfoOrAbandon(ObjectPointer);

            //check the extension. Raw data cannot be read by the bitmap class
            string ext = Path.GetExtension(dirInfo.szFileName).ToLower();
            if (ext == ".jpg" || ext == ".jpeg")
            {
                SendSDKCommand(delegate
                {
                    Bitmap bmp = null;
                    IntPtr streamRef = IntPtr.Zero, jpgPointer = IntPtr.Zero;
                    ulong length = 0;

                    try
                    {
                        //create memory stream
                        uint err = EdsCreateMemoryStream(dirInfo.Size, out streamRef);
                        if (err != EDS_ERR_OK)
                        {
                            //DownloadData never ran, so nothing completed the transfer
                            streamRef = IntPtr.Zero;
                            AbandonTransfer(ObjectPointer);
                            Error = err;
                        }

                        //download data to the stream
                        lock (STAThread.ExecLock) { DownloadData(ObjectPointer, streamRef); }
                        Error = EdsGetPointer(streamRef, out jpgPointer);
                        Error = EdsGetLength(streamRef, out length);

                        unsafe
                        {
                            //create a System.IO.Stream from the pointer
                            using (UnmanagedMemoryStream ums = new UnmanagedMemoryStream((byte*)jpgPointer.ToPointer(), (long)length, (long)length, FileAccess.Read))
                            {
                                //create bitmap from stream (it's a normal jpeg image)
                                bmp = new Bitmap(ums);
                            }
                        }
                    }
                    finally
                    {
                        //release data, also when the download or the decode failed
                        if (streamRef != IntPtr.Zero) EdsRelease(streamRef);
                    }

                    //Fire the event with the image
                    if (ImageDownloaded != null) ImageDownloaded(bmp);
                }, true, "DownloadImage(Bitmap)");
            }
            else
            {
                //if it's a RAW image, cancel the download and release the image
                SendSDKCommand(delegate { Error = EdsDownloadCancel(ObjectPointer); });
                Error = EdsRelease(ObjectPointer);
            }
        }

        /// <summary>
        /// Gets the thumbnail of an image (can be raw or jpg)
        /// </summary>
        /// <param name="filepath">The filename of the image</param>
        /// <returns>The thumbnail of the image</returns>
        public Bitmap GetFileThumb(string filepath)
        {
            IntPtr stream;
            //create a filestream to given file
            Error = EdsCreateFileStream(filepath, EdsFileCreateDisposition.OpenExisting, EdsAccess.Read, out stream);
            return GetImage(stream, EdsImageSource.Thumbnail);
        }

        /// <summary>
        /// Downloads data from the camera
        /// </summary>
        /// <param name="ObjectPointer">Pointer to the object</param>
        /// <param name="stream">Pointer to the stream created in advance</param>
        private void DownloadData(IntPtr ObjectPointer, IntPtr stream)
        {
            bool downloaded = false;
            try
            {
                //get information about the object
                EdsDirectoryItemInfo dirInfo;
                Error = EdsGetDirectoryItemInfo(ObjectPointer, out dirInfo);
                //set progress event
                Error = EdsSetProgressCallback(stream, SDKProgressCallbackEvent, EdsProgressOption.Periodically, ObjectPointer);
                //download the data
                Error = EdsDownload(ObjectPointer, dirInfo.Size, stream);
                downloaded = true;
            }
            finally
            {
                //set the download as complete and release the object. Both always
                //run: on a failed download the old `Error =` here threw from the
                //finally, replacing the real error (e.g. 0xA8 stream write) with the
                //clean-up's, and skipped the EdsRelease.
                uint done = EdsDownloadComplete(ObjectPointer);
                uint released = EdsRelease(ObjectPointer);
                if (downloaded) { Error = done; Error = released; }
            }
        }

        /// <summary>
        /// Creates a Bitmap out of a stream
        /// </summary>
        /// <param name="img_stream">Image stream</param>
        /// <param name="imageSource">Type of image</param>
        /// <returns>The bitmap from the stream</returns>
        private Bitmap GetImage(IntPtr img_stream, EdsImageSource imageSource)
        {
            IntPtr stream = IntPtr.Zero;
            IntPtr img_ref = IntPtr.Zero;
            IntPtr streamPointer = IntPtr.Zero;
            EdsImageInfo imageInfo;

            try
            {
                //create reference and get image info
                Error = EdsCreateImageRef(img_stream, out img_ref);
                Error = EdsGetImageInfo(img_ref, imageSource, out imageInfo);

                EdsSize outputSize = new EdsSize();
                outputSize.width = imageInfo.EffectiveRect.width;
                outputSize.height = imageInfo.EffectiveRect.height;
                //calculate amount of data
                int datalength = outputSize.height * outputSize.width * 3;
                //create buffer that stores the image
                byte[] buffer = new byte[datalength];
                //create a stream to the buffer

                IntPtr ptr = new IntPtr();
                Marshal.StructureToPtr<byte[]>(buffer, ptr, false);


                Error = EdsCreateMemoryStreamFromPointer(ptr, (uint)datalength, out stream);
                //load image into the buffer
                Error = EdsGetImage(img_ref, imageSource, EdsTargetImageType.RGB, imageInfo.EffectiveRect, outputSize, stream);

                //create output bitmap
                Bitmap bmp = new Bitmap(outputSize.width, outputSize.height, PixelFormat.Format24bppRgb);

                //assign values to bitmap and make BGR from RGB (System.Drawing (i.e. GDI+) uses BGR)
                unsafe
                {
                    BitmapData data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadWrite, bmp.PixelFormat);

                    byte* outPix = (byte*)data.Scan0;
                    fixed (byte* inPix = buffer)
                    {
                        for (int i = 0; i < datalength; i += 3)
                        {
                            outPix[i] = inPix[i + 2];//Set B value with R value
                            outPix[i + 1] = inPix[i + 1];//Set G value
                            outPix[i + 2] = inPix[i];//Set R value with B value
                        }
                    }
                    bmp.UnlockBits(data);
                }

                return bmp;
            }
            finally
            {
                //Release all data
                if (img_stream != IntPtr.Zero) EdsRelease(img_stream);
                if (img_ref != IntPtr.Zero) EdsRelease(img_ref);
                if (stream != IntPtr.Zero) EdsRelease(stream);
            }
        }

        #endregion

        #region Get Settings

        /// <summary>
        /// Gets the list of possible values for the current camera to set.
        /// Only the PropertyIDs "AEModeSelect", "ISO", "Av", "Tv", "MeteringMode" and "ExposureCompensation" are allowed.
        /// </summary>
        /// <param name="PropID">The property ID</param>
        /// <returns>A list of available values for the given property ID</returns>
        public List<int> GetSettingsList(uint PropID)
        {
            if (MainCamera.Ref != IntPtr.Zero)
            {
                //a list of settings can only be retrieved for following properties
                if (PropID == PropID_AEModeSelect || PropID == PropID_ISOSpeed || PropID == PropID_Av
                    || PropID == PropID_Tv || PropID == PropID_MeteringMode || PropID == PropID_ExposureCompensation)
                {
                    //get the list of possible values
                    EdsPropertyDesc des = new EdsPropertyDesc();
                    Error = EdsGetPropertyDesc(MainCamera.Ref, PropID, out des);
                    return des.PropDesc.Take(des.NumElements).ToList();
                }
                else throw new ArgumentException("Method cannot be used with this Property ID");
            }
            else { throw new ArgumentNullException("Camera or camera reference is null/zero"); }
        }

        /// <summary>
        /// Gets the current setting of given property ID as an uint
        /// </summary>
        /// <param name="PropID">The property ID</param>
        /// <returns>The current setting of the camera</returns>
        public uint GetSetting(uint PropID)
        {
            if (MainCamera.Ref != IntPtr.Zero)
            {
                uint property = 0;
                Error = EdsGetPropertyData(MainCamera.Ref, PropID, 0, out property);
                return property;
            }
            else { throw new ArgumentNullException("Camera or camera reference is null/zero"); }
        }

        /// <summary>
        /// Gets the current setting of given property ID as a string
        /// </summary>
        /// <param name="PropID">The property ID</param>
        /// <returns>The current setting of the camera</returns>
        public string GetStringSetting(uint PropID)
        {
            if (MainCamera.Ref != IntPtr.Zero)
            {
                string data = String.Empty;
                EdsGetPropertyData(MainCamera.Ref, PropID, 0, out data);
                return data;
            }
            else { throw new ArgumentNullException("Camera or camera reference is null/zero"); }
        }

        /// <summary>
        /// Gets the current setting of given property ID as a struct
        /// </summary>
        /// <param name="PropID">The property ID</param>
        /// <typeparam name="T">One of the EDSDK structs</typeparam>
        /// <returns>The current setting of the camera</returns>
        public T GetStructSetting<T>(uint PropID) where T : struct
        {
            if (MainCamera.Ref != IntPtr.Zero)
            {
                //get type and size of struct
                Type structureType = typeof(T);
                int bufferSize = Marshal.SizeOf(structureType);

                //allocate memory
                IntPtr ptr = Marshal.AllocHGlobal(bufferSize);
                //retrieve value
                Error = EdsGetPropertyData(MainCamera.Ref, PropID, 0, bufferSize, ptr);

                try
                {
                    //convert pointer to managed structure
                    T data = (T)Marshal.PtrToStructure(ptr, structureType);
                    return data;
                }
                finally
                {
                    if (ptr != IntPtr.Zero)
                    {
                        //free the allocated memory
                        Marshal.FreeHGlobal(ptr);
                        ptr = IntPtr.Zero;
                    }
                }
            }
            else { throw new ArgumentNullException("Camera or camera reference is null/zero"); }
        }

        #endregion

        #region Set Settings

        /// <summary>
        /// Sets an uint value for the given property ID
        /// </summary>
        /// <param name="PropID">The property ID</param>
        /// <param name="Value">The value which will be set</param>
        public void SetSetting(uint PropID, uint Value)
        {
            if (MainCamera.Ref != IntPtr.Zero)
            {
                SendSDKCommand(delegate
                {
                    int propsize;
                    EdsDataType proptype;
                    //get size of property
                    Error = EdsGetPropertySize(MainCamera.Ref, PropID, 0, out proptype, out propsize);
                    //set given property
                    Error = EdsSetPropertyData(MainCamera.Ref, PropID, 0, propsize, Value);
                });
            }
            else { throw new ArgumentNullException("Camera or camera reference is null/zero"); }
        }

        /// <summary>
        /// Sets a string value for the given property ID
        /// </summary>
        /// <param name="PropID">The property ID</param>
        /// <param name="Value">The value which will be set</param>
        public void SetStringSetting(uint PropID, string Value)
        {
            if (MainCamera.Ref != IntPtr.Zero)
            {
                if (Value == null) throw new ArgumentNullException("String must not be null");

                //convert string to byte array
                byte[] propertyValueBytes = System.Text.Encoding.ASCII.GetBytes(Value + '\0');
                int propertySize = propertyValueBytes.Length;

                //check size of string
                if (propertySize > 32) throw new ArgumentOutOfRangeException("Value must be smaller than 32 bytes");

                //set value
                SendSDKCommand(delegate { Error = EdsSetPropertyData(MainCamera.Ref, PropID, 0, 32, propertyValueBytes); });
            }
            else { throw new ArgumentNullException("Camera or camera reference is null/zero"); }
        }

        /// <summary>
        /// Sets a struct value for the given property ID
        /// </summary>
        /// <param name="PropID">The property ID</param>
        /// <param name="Value">The value which will be set</param>
        public void SetStructSetting<T>(uint PropID, T Value) where T : struct
        {
            if (MainCamera.Ref != IntPtr.Zero)
            {
                SendSDKCommand(delegate { Error = EdsSetPropertyData(MainCamera.Ref, PropID, 0, Marshal.SizeOf(typeof(T)), Value); });
            }
            else { throw new ArgumentNullException("Camera or camera reference is null/zero"); }
        }

        #endregion

        #region Live view

        /// <summary>
        /// Starts the live view
        /// </summary>
        public void StartLiveView()
        {
            if (!IsLiveViewOn)
            {
                SetSetting(PropID_Evf_OutputDevice, EvfOutputDevice_PC);
                IsLiveViewOn = true;
            }
        }

        /// <summary>
        /// Stops the live view
        /// </summary>
        public void StopLiveView(bool LVoff = true)
        {
            this.LVoff = LVoff;
            IsLiveViewOn = false;
        }

        /// <summary>
        /// Downloads the live view image
        /// </summary>
        private void DownloadEvf()
        {
            int gen;
            lock (_lvStateLock)
            {
                //a loop is already running and will keep running while IsLiveViewOn:
                //a second one would only fight it for the SDK lock
                if (_lvLoopRunning)
                {
                    Interlocked.Increment(ref _evfDupStarts);
                    return;
                }
                _lvLoopRunning = true;
                gen = ++_lvGeneration;
            }

            //clears the flag unless a newer loop owns it already
            void EndLoop()
            {
                lock (_lvStateLock) { if (_lvGeneration == gen) _lvLoopRunning = false; }
            }

            try
            {
                LVThread = STAThread.Create(delegate
            {
                IntPtr stream = IntPtr.Zero;
                try
                {
                    IntPtr jpgPointer;
                    IntPtr EvfImageRef = IntPtr.Zero;
                    UnmanagedMemoryStream ums;

                    uint err;
                    ulong length;
                    //create stream
                    Error = EdsCreateMemoryStream(0, out stream);

                    Interlocked.Exchange(ref _evfFrames, 0);
                    Interlocked.Exchange(ref _evfNotReady, 0);
                    Interlocked.Exchange(ref _evfDupStarts, 0);
                    Interlocked.Exchange(ref _evfStartTicks, System.Diagnostics.Stopwatch.GetTimestamp());

                    //run live view
                    while (true)
                    {
                        //exit check and "not running" in one step, so DownloadEvf never
                        //skips a start because of a loop that is already on its way out
                        lock (_lvStateLock)
                        {
                            if (!IsLiveViewOn)
                            {
                                if (_lvGeneration == gen) _lvLoopRunning = false;
                                break;
                            }
                        }
                        lock (STAThread.ExecLock)
                        {
                            //download current live view image
                            EvfImageRef = IntPtr.Zero;
                            err = EdsCreateEvfImageRef(stream, out EvfImageRef);
                            if (err == EDS_ERR_OK) err = EdsDownloadEvfImage(MainCamera.Ref, EvfImageRef);
                            if (err == EDS_ERR_OBJECT_NOTREADY)
                            {
                                Interlocked.Increment(ref _evfNotReady);
                                // 1.2.0 skipped this release and leaked one ref per retry
                                // (~70 per shot on a 1200D). Canon's sample releases it.
                                if (EvfImageRef != IntPtr.Zero) { EdsRelease(EvfImageRef); EvfImageRef = IntPtr.Zero; }
                                Thread.Sleep(4);
                                continue;
                            }
                            else Error = err;
                        }
                        Interlocked.Increment(ref _evfFrames);

                        //get pointer
                        Error = EdsGetPointer(stream, out jpgPointer);
                        Error = EdsGetLength(stream, out length);

                        //get some live view image metadata
                        if (!IsCoordSystemSet) { Evf_CoordinateSystem = GetEvfCoord(EvfImageRef); IsCoordSystemSet = true; }
                        Evf_ZoomRect = GetEvfZoomRect(EvfImageRef);
                        Evf_ZoomPosition = GetEvfPoints(PropID_Evf_ZoomPosition, EvfImageRef);
                        Evf_ImagePosition = GetEvfPoints(PropID_Evf_ImagePosition, EvfImageRef);

                        //release current evf image
                        if (EvfImageRef != IntPtr.Zero) { Error = EdsRelease(EvfImageRef); }

                        //create stream to image
                        unsafe { ums = new UnmanagedMemoryStream((byte*)jpgPointer.ToPointer(), (long)length, (long)length, FileAccess.Read); }

                        //fire the LiveViewUpdated event with the live view image stream
                        if (LiveViewUpdated != null) LiveViewUpdated(ums);
                        ums.Close();
                    }

                    //release and finish
                    IntPtr s = stream;
                    stream = IntPtr.Zero;
                    if (s != IntPtr.Zero) { Error = EdsRelease(s); }
                    //stop the live view - from a pool (MTA) thread, not from here. This
                    //thread is STA, so SetSetting -> ExecuteSafely handed the call to the
                    //STA execution loop, which has no message loop; now and then
                    //EdsSetPropertyData(Evf_OutputDevice) never returned there, holding
                    //ExecLock for good, and every later shot timed out on the lock
                    //(QBooth 01-12-2026: reproduced on a 1200D with External flash mode,
                    //dump = execution loop inside EdsSetPropertyData, this thread waiting
                    //in ExecuteSafely). Every other SetSetting the app makes comes from a
                    //pool thread and runs inline under ExecLock: same route here.
                    uint outputDevice = LVoff ? 0 : EvfOutputDevice_TFT;
                    var off = System.Threading.Tasks.Task.Run(() => SetSetting(PropID_Evf_OutputDevice, outputDevice));
                    try { off.Wait(); }
                    catch (AggregateException ae) when (ae.InnerException != null) { throw ae.InnerException; }
                }
                catch (Exception ex)
                {
                    //Live view died. It used to stop here without a trace; report why
                    //so a frozen feed can be explained from the caller's log.
                    EndLoop();
                    IsLiveViewOn = false;
                    if (stream != IntPtr.Zero) { try { EdsRelease(stream); } catch { } }
                    RaiseBackgroundError("LiveView", ex);
                }
            });
                LVThread.Start();
            }
            catch
            {
                //the thread never started: the next Evf_OutputDevice may try again
                EndLoop();
                throw;
            }
        }

        /// <summary>
        /// Get the live view ZoomRect value
        /// </summary>
        /// <param name="imgRef">The live view reference</param>
        /// <returns>ZoomRect value</returns>
        private EdsRect GetEvfZoomRect(IntPtr imgRef)
        {
            int size = Marshal.SizeOf(typeof(EdsRect));
            IntPtr ptr = Marshal.AllocHGlobal(size);

            uint err = EdsGetPropertyData(imgRef, PropID_Evf_ZoomPosition, 0, size, ptr);
            EdsRect rect = (EdsRect)Marshal.PtrToStructure(ptr, typeof(EdsRect));
            Marshal.FreeHGlobal(ptr);
            if (err == EDS_ERR_OK) return rect;
            else return new EdsRect();
        }

        /// <summary>
        /// Get the live view coordinate system
        /// </summary>
        /// <param name="imgRef">The live view reference</param>
        /// <returns>the live view coordinate system</returns>
        private EdsSize GetEvfCoord(IntPtr imgRef)
        {
            int size = Marshal.SizeOf(typeof(EdsSize));
            IntPtr ptr = Marshal.AllocHGlobal(size);
            uint err = EdsGetPropertyData(imgRef, PropID_Evf_CoordinateSystem, 0, size, ptr);
            EdsSize coord = (EdsSize)Marshal.PtrToStructure(ptr, typeof(EdsSize));
            Marshal.FreeHGlobal(ptr);
            if (err == EDS_ERR_OK) return coord;
            else return new EdsSize();
        }

        /// <summary>
        /// Get a live view EdsPoint value
        /// </summary>
        /// <param name="imgRef">The live view reference</param>
        /// <returns>a live view EdsPoint value</returns>
        private EdsPoint GetEvfPoints(uint PropID, IntPtr imgRef)
        {
            int size = Marshal.SizeOf(typeof(EdsPoint));
            IntPtr ptr = Marshal.AllocHGlobal(size);
            uint err = EdsGetPropertyData(imgRef, PropID, 0, size, ptr);
            EdsPoint data = (EdsPoint)Marshal.PtrToStructure(ptr, typeof(EdsPoint));
            Marshal.FreeHGlobal(ptr);
            if (err == EDS_ERR_OK) return data;
            else return new EdsPoint();
        }

        #endregion

        #region Filming

        /// <summary>
        /// Starts recording a video and downloads it when finished
        /// </summary>
        /// <param name="FilePath">Directory to where the final video will be saved to</param>
        public void StartFilming(string FilePath)
        {
            if (!IsFilming)
            {
                StartFilming();
                this.DownloadVideo = true;
                ImageSaveDirectory = FilePath;
            }
        }

        /// <summary>
        /// Starts recording a video
        /// </summary>
        public void StartFilming()
        {
            if (!IsFilming)
            {
                //Check if the camera is ready to film
                if (GetSetting(PropID_Record) != 3) throw new InvalidOperationException("Camera is not in film mode");

                IsFilming = true;

                //to restore the current setting after recording
                PrevSaveTo = GetSetting(PropID_SaveTo);
                //when recording videos, it has to be saved on the camera internal memory
                SetSetting(PropID_SaveTo, (uint)EdsSaveTo.Camera);
                this.DownloadVideo = false;
                //start the video recording
                SendSDKCommand(delegate { Error = EdsSetPropertyData(MainCamera.Ref, PropID_Record, 0, 4, 4); });
            }
        }

        /// <summary>
        /// Stops recording a video
        /// </summary>
        public void StopFilming()
        {
            if (IsFilming)
            {
                SendSDKCommand(delegate
                {
                    //Shut off live view (it will hang otherwise)
                    StopLiveView(false);
                    //stop video recording
                    Error = EdsSetPropertyData(MainCamera.Ref, PropID_Record, 0, 4, 0);
                });
                //set back to previous state
                SetSetting(PropID_SaveTo, PrevSaveTo);
                IsFilming = false;
            }
        }

        #endregion

        #region Taking photos

        /// <summary>
        /// Press the shutter button
        /// </summary>
        /// <param name="state">State of the shutter button</param>
        public void PressShutterButton(EdsShutterButton state)
        {
            //start thread to not block everything
            SendSDKCommand(delegate
            {
                //send command to camera
                lock (STAThread.ExecLock) { Error = EdsSendCommand(MainCamera.Ref, CameraCommand_PressShutterButton, (int)state); };
            }, true, "PressShutterButton");
        }

        /// <summary>
        /// Takes a photo with the current camera settings
        /// </summary>
        public void TakePhoto()
        {
            //start thread to not block everything
            SendSDKCommand(delegate
            {
                //send command to camera
                lock (STAThread.ExecLock) { Error = EdsSendCommand(MainCamera.Ref, CameraCommand_TakePicture, 0); };
            }, true, "TakePhoto");
        }

        /// <summary>
        /// Takes a photo in bulb mode with the current camera settings
        /// </summary>
        /// <param name="BulbTime">The time in milliseconds for how long the shutter will be open</param>
        public void TakePhoto(uint BulbTime)
        {
            //bulbtime has to be at least a second
            if (BulbTime < 1000) { throw new ArgumentException("Bulbtime has to be bigger than 1000ms"); }

            //start thread to not block everything
            SendSDKCommand(delegate
            {
                //open the shutter
                lock (STAThread.ExecLock) { Error = EdsSendCommand(MainCamera.Ref, CameraCommand_BulbStart, 0); }
                //wait for the specified time
                Thread.Sleep((int)BulbTime);
                //close shutter
                lock (STAThread.ExecLock) { Error = EdsSendCommand(MainCamera.Ref, CameraCommand_BulbEnd, 0); }
            }, true, "TakePhoto(Bulb)");
        }

        #endregion

        #region Other

        /// <summary>
        /// Sends a command to the camera safely
        /// </summary>
        private void SendSDKCommand(Action command, bool longTask = false, string operation = null)
        {
            if (longTask)
            {
                //A long task runs on its own thread, so the caller has already returned
                //and can't catch anything thrown here. Unguarded, one failed SDK call
                //(e.g. 0xA8 while saving a photo) killed the whole process. Report it
                //through BackgroundError instead.
                STAThread.Create(delegate
                {
                    try { command(); }
                    catch (Exception ex) { RaiseBackgroundError(operation ?? "SDKCommand", ex); }
                }).Start();
            }
            else STAThread.ExecuteSafely(command);
        }

        /// <summary>
        /// Fires BackgroundError. A throwing subscriber must not bring back the very
        /// crash this exists to prevent, so its own exceptions are dropped.
        /// </summary>
        private void RaiseBackgroundError(string operation, Exception ex)
        {
            try { BackgroundError?.Invoke(operation, ex); }
            catch { }
        }

        /// <summary>
        /// Tells the camera that there is enough space on the HDD if SaveTo is set to Host
        /// This method does not use the actual free space!
        /// </summary>
        public void SetCapacity()
        {
            //create new capacity struct
            EdsCapacity capacity = new EdsCapacity();

            //set big enough values
            capacity.Reset = 1;
            capacity.BytesPerSector = 0x1000;
            capacity.NumberOfFreeClusters = 0x7FFFFFFF;

            //set the values to camera
            SendSDKCommand(delegate { Error = EdsSetCapacity(MainCamera.Ref, capacity); });
        }

        /// <summary>
        /// Tells the camera how much space is available on the host PC
        /// </summary>
        /// <param name="BytesPerSector">Bytes per sector on HD</param>
        /// <param name="NumberOfFreeClusters">Number of free clusters on HD</param>
        public void SetCapacity(int BytesPerSector, int NumberOfFreeClusters)
        {
            //create new capacity struct
            EdsCapacity capacity = new EdsCapacity();

            //set given values
            capacity.Reset = 1;
            capacity.BytesPerSector = BytesPerSector;
            capacity.NumberOfFreeClusters = NumberOfFreeClusters;

            //set the values to camera
            SendSDKCommand(delegate { Error = EdsSetCapacity(MainCamera.Ref, capacity); });
        }

        /// <summary>
        /// Moves the focus (only works while in live view)
        /// </summary>
        /// <param name="Speed">Speed and direction of focus movement</param>
        public void SetFocus(uint Speed)
        {
            if (IsLiveViewOn) SendSDKCommand(delegate { Error = EdsSendCommand(MainCamera.Ref, CameraCommand_DriveLensEvf, (int)Speed); });
        }

        /// <summary>
        /// Sets the WB of the live view while in live view
        /// </summary>
        /// <param name="x">X Coordinate</param>
        /// <param name="y">Y Coordinate</param>
        public void SetManualWBEvf(ushort x, ushort y)
        {
            if (IsLiveViewOn)
            {
                //converts the coordinates to a form the camera accepts
                byte[] xa = BitConverter.GetBytes(x);
                byte[] ya = BitConverter.GetBytes(y);
                uint coord = BitConverter.ToUInt32(new byte[] { xa[0], xa[1], ya[0], ya[1] }, 0);
                //send command to camera
                SendSDKCommand(delegate { Error = EdsSendCommand(MainCamera.Ref, CameraCommand_DoClickWBEvf, (int)coord); });
            }
        }

        /// <summary>
        /// Gets all volumes, folders and files existing on the camera
        /// </summary>
        /// <returns>A CameraFileEntry with all informations</returns>
        public CameraFileEntry GetAllEntries()
        {
            //create the main entry which contains all subentries
            CameraFileEntry MainEntry = new CameraFileEntry("Camera", true);

            //get the number of volumes currently installed in the camera
            int VolumeCount;
            Error = EdsGetChildCount(MainCamera.Ref, out VolumeCount);
            List<CameraFileEntry> VolumeEntries = new List<CameraFileEntry>();

            //iterate through all of them
            for (int i = 0; i < VolumeCount; i++)
            {
                //get information about volume
                IntPtr ChildPtr;
                Error = EdsGetChildAtIndex(MainCamera.Ref, i, out ChildPtr);
                EdsVolumeInfo vinfo = new EdsVolumeInfo();
                SendSDKCommand(delegate { Error = EdsGetVolumeInfo(ChildPtr, out vinfo); });

                //ignore the HDD
                if (vinfo.szVolumeLabel != "HDD")
                {
                    //add volume to the list
                    VolumeEntries.Add(new CameraFileEntry("Volume" + i + "(" + vinfo.szVolumeLabel + ")", true));
                    //get all child entries on this volume
                    VolumeEntries[i].AddSubEntries(GetChildren(ChildPtr));
                }
                //release the volume
                Error = EdsRelease(ChildPtr);
            }
            //add all volumes to the main entry and return it
            MainEntry.AddSubEntries(VolumeEntries.ToArray());
            return MainEntry;
        }

        /// <summary>
        /// Locks or unlocks the cameras UI
        /// </summary>
        /// <param name="LockState">True for locked, false to unlock</param>
        public void UILock(bool LockState)
        {
            SendSDKCommand(delegate
            {
                if (LockState == true) Error = EdsSendStatusCommand(MainCamera.Ref, CameraState_UILock, 0);
                else Error = EdsSendStatusCommand(MainCamera.Ref, CameraState_UIUnLock, 0);
            });
        }

        /// <summary>
        /// Gets the children of a camera folder/volume. Recursive method.
        /// </summary>
        /// <param name="ptr">Pointer to volume or folder</param>
        /// <returns></returns>
        private CameraFileEntry[] GetChildren(IntPtr ptr)
        {
            int ChildCount;
            //get children of first pointer
            Error = EdsGetChildCount(ptr, out ChildCount);
            if (ChildCount > 0)
            {
                //if it has children, create an array of entries
                CameraFileEntry[] MainEntry = new CameraFileEntry[ChildCount];
                for (int i = 0; i < ChildCount; i++)
                {
                    IntPtr ChildPtr;
                    //get children of children
                    Error = EdsGetChildAtIndex(ptr, i, out ChildPtr);
                    //get the information about this children
                    EdsDirectoryItemInfo ChildInfo = new EdsDirectoryItemInfo();
                    SendSDKCommand(delegate { Error = EdsGetDirectoryItemInfo(ChildPtr, out ChildInfo); });

                    //create entry from information
                    MainEntry[i] = new CameraFileEntry(ChildInfo.szFileName, GetBool(ChildInfo.isFolder));
                    if (!MainEntry[i].IsFolder)
                    {
                        //if it's not a folder, create thumbnail and safe it to the entry
                        IntPtr stream;
                        Error = EdsCreateMemoryStream(0, out stream);
                        SendSDKCommand(delegate { Error = EdsDownloadThumbnail(ChildPtr, stream); });
                        MainEntry[i].AddThumb(GetImage(stream, EdsImageSource.Thumbnail));
                    }
                    else
                    {
                        //if it's a folder, check for children with recursion
                        CameraFileEntry[] retval = GetChildren(ChildPtr);
                        if (retval != null) MainEntry[i].AddSubEntries(retval);
                    }
                    //release current children
                    EdsRelease(ChildPtr);
                }
                return MainEntry;
            }
            else return null;
        }

        /// <summary>
        /// Converts an int to a bool
        /// </summary>
        /// <param name="val">Value</param>
        /// <returns>A bool created from the value</returns>
        private bool GetBool(int val)
        {
            if (val == 0) return false;
            else return true;
        }

        #endregion

        #endregion
    }
}
