using System;
using System.Linq;
using System.Reflection;
using HamCheckin.Native.App.Media;
using Xunit;

namespace HamCheckin.Native.UiTests;

public sealed class MicrophoneCaptureTests
{
    [Fact]
    public void CalculatePeakReturnsOneForMinimumSignedSample()
    {
        var data = BitConverter.GetBytes(short.MinValue);

        Assert.Equal(1f, MicrophoneCapture.CalculatePeak(data));
    }

    [Fact]
    public void CalculatePeakReturnsZeroForZeroSample()
    {
        var data = BitConverter.GetBytes((short)0);

        Assert.Equal(0f, MicrophoneCapture.CalculatePeak(data));
    }

    [Fact]
    public void CalculatePeakReturnsNormalizedMaximumForPositiveMaximumSample()
    {
        var data = BitConverter.GetBytes(short.MaxValue);

        Assert.Equal(32767 / 32768f, MicrophoneCapture.CalculatePeak(data));
    }

    [Fact]
    public void MediaFoundationMethodsPreserveRawHResults()
    {
        var interfaces = new[]
        {
            typeof(IMFAttributes),
            typeof(IMFMediaType),
            typeof(IMFMediaBuffer),
            typeof(IMFSample),
            typeof(IMFSinkWriter)
        };
        var methods = interfaces
            .SelectMany(type => type.GetMethods())
            .Where(method => method.ReturnType == typeof(int))
            .ToArray();

        Assert.NotEmpty(methods);
        Assert.All(methods, method => Assert.True(
            (method.GetMethodImplementationFlags() & MethodImplAttributes.PreserveSig) != 0,
            $"{method.DeclaringType!.Name}.{method.Name} must preserve HRESULTs."));
    }

    [Fact]
    public void MediaTypeRepresentationGuidArgumentsArePassedByValue()
    {
        var getRepresentation = typeof(IMFMediaType).GetMethod(nameof(IMFMediaType.GetRepresentation))!;
        var freeRepresentation = typeof(IMFMediaType).GetMethod(nameof(IMFMediaType.FreeRepresentation))!;

        Assert.Equal(typeof(Guid), getRepresentation.GetParameters()[0].ParameterType);
        Assert.Equal(typeof(Guid), freeRepresentation.GetParameters()[0].ParameterType);
    }

    [Fact]
    public void WaveInGetDevCapsDeviceIdIsPointerSized()
    {
        var method = typeof(WinMm).GetMethod(
            nameof(WinMm.waveInGetDevCaps),
            BindingFlags.NonPublic | BindingFlags.Static)!;

        Assert.Equal(typeof(nuint), method.GetParameters()[0].ParameterType);
    }

    [Fact]
    public void WaveInOpenDeviceIdIsUnsignedInt()
    {
        var method = typeof(WinMm).GetMethod(
            nameof(WinMm.waveInOpen),
            BindingFlags.NonPublic | BindingFlags.Static)!;

        Assert.Equal(typeof(uint), method.GetParameters()[1].ParameterType);
    }
}
