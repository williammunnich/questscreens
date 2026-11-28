// -----------------------------------------------------------------------------
// Dictation.cs
//
// What this file is for:
//   Talk to type. Make a FIST with the LEFT hand and hold it while speaking;
//   open the hand to finish. The headset microphone is streamed to the Mac
//   (Sources/DictationServer.swift, TCP port 9948, protocol "QSA1": framed
//   messages start / 16 kHz 16-bit audio / end), which recognises the speech and
//   types the text into whatever app has focus.
//   A red dot glows above the fist while listening; a rising beep marks the
//   start and a falling beep the end.
//
//   Fist = the four fingertips (index to little) all within 6.5 cm of the palm
//   for a quarter of a second; it ends when two or more open past 8.5 cm (the
//   gap stops flicker). The left hand is used so the right can stay on the trackpad.
//
//   The microphone starts on the first fist and then keeps running (cheaper than
//   starting it each time, which would cut off the first words).
//   Permission: android.permission.RECORD_AUDIO (Unity adds it to the manifest
//   because this script uses Microphone; build-quest.sh grants it over adb).
//
// Project: Quest Screens
// @author Claude (Anthropic), made with Claude Code for the Quest Screens project
// @date Last edited 2026-11-27
// -----------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Threading;
using UnityEngine;
using UnityEngine.XR.Hands;

/// <summary>
/// Fist detection, microphone capture, and streaming the audio to the Mac.
/// </summary>
public class Dictation : MonoBehaviour
{
    /// <summary>Mac address and dictation port (over USB: adb reverse tcp:9948 tcp:9948).</summary>
    public string macHost = "127.0.0.1";
    public int macPort = 9948;

    /// <summary>Material for the "listening" dot (colour set in code).</summary>
    public Material dotMaterial;

    /// <summary>Fist thresholds in metres (see the file header).</summary>
    public float closedDistance = 0.065f, openDistance = 0.085f;

    /// <summary>Sample rate the Mac expects.</summary>
    private const int Rate = 16000;

    /// <summary>The looping microphone clip, and where we have read up to in it.</summary>
    private AudioClip _mic;
    private int _readPosition;

    /// <summary>True while listening (fist held), and since when the fist has been closed.</summary>
    private bool _listening;
    private float _closedSince = -1f;

    /// <summary>Messages for the network thread: (kind, payload).</summary>
    private readonly ConcurrentQueue<(byte kind, byte[] payload)> _outbox = new ConcurrentQueue<(byte, byte[])>();
    private readonly AutoResetEvent _wake = new AutoResetEvent(false);
    private Thread _thread;
    private volatile bool _running;

    /// <summary>The listening dot, the sound player and the two beeps.</summary>
    private Transform _dot;
    private AudioSource _audio;
    private AudioClip _startBeep, _endBeep;

    /// <summary>The hand subsystem, found on first use.</summary>
    private XRHandSubsystem _hands;

    /// <summary>Starts the network thread and makes the dot and beeps.</summary>
    private void Start()
    {
        _running = true;
        _thread = new Thread(NetworkLoop) { IsBackground = true, Name = "QS-dictation" };
        _thread.Start();

        _dot = GameObject.CreatePrimitive(PrimitiveType.Sphere).transform;
        _dot.name = "Dictation Dot";
        Destroy(_dot.GetComponent<Collider>());
        _dot.SetParent(transform, false);
        _dot.localScale = Vector3.one * 0.018f;
        Renderer dotRenderer = _dot.GetComponent<Renderer>();
        if (dotMaterial != null) dotRenderer.sharedMaterial = dotMaterial;
        var block = new MaterialPropertyBlock();
        block.SetColor("_BaseColor", new Color(1f, 0.25f, 0.25f));
        dotRenderer.SetPropertyBlock(block);
        _dot.gameObject.SetActive(false);

        _audio = gameObject.AddComponent<AudioSource>();
        _audio.playOnAwake = false;
        _startBeep = MakeSweep(660f, 990f);
        _endBeep = MakeSweep(990f, 660f);
    }

    /// <summary>Every frame: fist state, microphone samples, and the dot.</summary>
    private void Update()
    {
        bool fist = TryFist(out Vector3 palm);
        if (!_listening)
        {
            if (fist)
            {
                if (_closedSince < 0f) _closedSince = Time.time;
                if (Time.time - _closedSince > 0.25f) Begin();
            }
            else _closedSince = -1f;
        }
        else
        {
            SendNewSamples();
            if (!fist) End();
        }

        _dot.gameObject.SetActive(_listening);
        if (_listening) _dot.position = palm + Vector3.up * 0.09f;
    }

    /// <summary>
    /// Whether the left hand is a fist (with hysteresis), and where its palm is.
    /// </summary>
    /// <param name="palm">Palm position (world).</param>
    /// <returns>True for a fist.</returns>
    private bool TryFist(out Vector3 palm)
    {
        palm = default;
        if (_hands == null || !_hands.running)
        {
            var list = new System.Collections.Generic.List<XRHandSubsystem>();
            SubsystemManager.GetSubsystems(list);
            _hands = list.Find(s => s.running);
            if (_hands == null) return false;
        }
        XRHand hand = _hands.leftHand;
        if (!hand.isTracked || !hand.GetJoint(XRHandJointID.Palm).TryGetPose(out Pose palmPose)) return false;
        palm = palmPose.position;
        int closed = 0, open = 0;
        foreach (XRHandJointID tip in new[] { XRHandJointID.IndexTip, XRHandJointID.MiddleTip, XRHandJointID.RingTip, XRHandJointID.LittleTip })
        {
            if (!hand.GetJoint(tip).TryGetPose(out Pose tipPose)) return false;
            float distance = Vector3.Distance(tipPose.position, palm);
            if (distance < closedDistance) closed++;
            if (distance > openDistance) open++;
        }
        return _listening ? open < 2 : closed == 4;
    }

    /// <summary>Starts listening: microphone on (first time), "start" to the Mac, beep.</summary>
    private void Begin()
    {
        if (_mic == null)
        {
            _mic = Microphone.Start(null, true, 10, Rate);
            if (_mic == null)
            {
                QSLog.Action("dictation: microphone could not start (permission?)");
                return;
            }
        }
        _readPosition = Microphone.GetPosition(null);
        _listening = true;
        Enqueue(1, Array.Empty<byte>());
        _audio.PlayOneShot(_startBeep);
        QSLog.Action("dictation started (left fist)");
    }

    /// <summary>Stops listening: last samples and "end" to the Mac, beep.</summary>
    private void End()
    {
        SendNewSamples();
        _listening = false;
        _closedSince = -1f;
        Enqueue(3, Array.Empty<byte>());
        _audio.PlayOneShot(_endBeep);
        QSLog.Action("dictation ended");
    }

    /// <summary>
    /// Sends the microphone samples recorded since the last call, as 16-bit PCM.
    /// The clip loops, so the reading position wraps around.
    /// </summary>
    private void SendNewSamples()
    {
        if (_mic == null) return;
        int position = Microphone.GetPosition(null);
        int count = position - _readPosition;
        if (count < 0) count += _mic.samples;
        if (count <= 0) return;
        var samples = new float[count];
        // GetData wraps around the end of a looping clip by itself.
        _mic.GetData(samples, _readPosition);
        _readPosition = position;
        var bytes = new byte[count * 2];
        for (int i = 0; i < count; i++)
        {
            short value = (short)Mathf.Clamp(samples[i] * 32767f, short.MinValue, short.MaxValue);
            bytes[i * 2] = (byte)(value & 0xFF);
            bytes[i * 2 + 1] = (byte)((value >> 8) & 0xFF);
        }
        Enqueue(2, bytes);
    }

    /// <summary>
    /// Queues one message for the network thread.
    /// </summary>
    /// <param name="kind">1 start, 2 audio, 3 end.</param>
    /// <param name="payload">Message bytes.</param>
    private void Enqueue(byte kind, byte[] payload)
    {
        _outbox.Enqueue((kind, payload));
        _wake.Set();
    }

    /// <summary>Body of the network thread: connect, send framed messages, reconnect after errors.</summary>
    private void NetworkLoop()
    {
        while (_running)
        {
            try
            {
                using (var client = new TcpClient())
                {
                    client.NoDelay = true;
                    client.Connect(macHost, macPort);
                    NetworkStream stream = client.GetStream();
                    while (_running)
                    {
                        _wake.WaitOne(200);
                        while (_outbox.TryDequeue(out var message))
                        {
                            var header = new byte[5];
                            header[0] = message.kind;
                            int length = message.payload.Length;
                            header[1] = (byte)(length >> 24); header[2] = (byte)(length >> 16);
                            header[3] = (byte)(length >> 8); header[4] = (byte)length;
                            stream.Write(header, 0, 5);
                            if (length > 0) stream.Write(message.payload, 0, length);
                        }
                    }
                }
            }
            catch (Exception)
            {
                // Mac not ready: drop queued audio (it is stale) and try again in a second.
                while (_outbox.TryDequeue(out _)) { }
            }
            if (_running) Thread.Sleep(1000);
        }
    }

    /// <summary>Ends the network thread and the microphone.</summary>
    private void OnDestroy()
    {
        _running = false;
        _wake.Set();
        if (_mic != null) Microphone.End(null);
    }

    /// <summary>
    /// Makes a short beep sliding from one pitch to another (0.15 s), in code.
    /// </summary>
    /// <param name="from">Start frequency (Hz).</param>
    /// <param name="to">End frequency (Hz).</param>
    /// <returns>The clip.</returns>
    private static AudioClip MakeSweep(float from, float to)
    {
        const int SampleRate = 44100;
        int length = (int)(SampleRate * 0.15f);
        var samples = new float[length];
        float phase = 0f;
        for (int i = 0; i < length; i++)
        {
            float t = (float)i / length;
            phase += 2f * Mathf.PI * Mathf.Lerp(from, to, t) / SampleRate;
            float fade = Mathf.Min(1f, Mathf.Min(i, length - i) / (SampleRate * 0.01f));
            samples[i] = Mathf.Sin(phase) * 0.3f * fade;
        }
        AudioClip clip = AudioClip.Create("Sweep", length, 1, SampleRate, false);
        clip.SetData(samples, 0);
        return clip;
    }
}
