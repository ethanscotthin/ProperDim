/*
 * Copyright (C) [2026] [Kevin Stanislawski]]
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program.  If not, see <https://www.gnu.org/licenses/>.
 */

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace ProperDim;

public class HardwareGammaService : IDisposable
{
	private const double MaximumGreenOutputGain = 0.72;
	private const double MaximumBlueOutputGain = 0.36;

	private Timer _watchdogTimer;
	private bool _isRunning;
	private readonly int _intervalMs = 1000;

	private readonly ConcurrentDictionary<string, double> _targetGammas = new();
	private readonly ConcurrentDictionary<string, double> _targetWarmths = new();
	private readonly ConcurrentDictionary<string, double> _appliedGammas = new();
	private readonly ConcurrentDictionary<string, double> _appliedWarmths = new();
	private readonly Lock _rampLock = new();
	private double _currentGlobalBrightness = 1.0;
	private double _currentWarmth;

	private RAMP _sharedRamp = new()
	{
		Red = new ushort[256],
		Green = new ushort[256],
		Blue = new ushort[256]
	};

	public HardwareGammaService()
	{
		_isRunning = false;
		NativeMethods.MagInitialize();
	}

	public void Start()
	{
		if (_isRunning) return;
		_isRunning = true;
		if (_watchdogTimer == null)
		{
			_watchdogTimer = new Timer(WatchdogTick, null, 0, Timeout.Infinite);
		}
		else
		{
			_watchdogTimer.Change(0, Timeout.Infinite);
		}
	}

	public void Stop()
	{
		_isRunning = false;
		_watchdogTimer?.Change(Timeout.Infinite, Timeout.Infinite);
	}

	public void SetTargetGamma(string deviceName, double gamma, double warmth = 0.0)
	{
		warmth = Math.Clamp(warmth, 0.0, 1.0);
		_targetGammas[deviceName] = gamma;
		_targetWarmths[deviceName] = warmth;
		ApplyGamma(deviceName, gamma, warmth);
	}

	public static bool TestGammaSupport(string deviceName)
	{
		using SafeDcHandle dc = NativeMethods.CreateDC(null, deviceName, null, IntPtr.Zero);
		if (!dc.IsInvalid)
		{
			RAMP testRamp = new() { Red = new ushort[256], Green = new ushort[256], Blue = new ushort[256] };
			// This returns false if the driver lacks a physical Look-Up Table
			return NativeMethods.GetDeviceGammaRamp(dc, ref testRamp);
		}
		return false;
	}

	public void SetGlobalMagnification(double globalBrightness, double warmth = 0.0)
	{
		warmth = Math.Clamp(warmth, 0.0, 1.0);
		if (Math.Abs(_currentGlobalBrightness - globalBrightness) < 0.0001
			&& Math.Abs(_currentWarmth - warmth) < 0.0001) return;

		var effect = CreateGlobalColorEffect(globalBrightness, warmth);
		if (NativeMethods.MagSetFullscreenColorEffect(ref effect))
		{
			_currentGlobalBrightness = globalBrightness;
			_currentWarmth = warmth;
		}
		else
		{
			Debug.WriteLine($"Unable to apply the global brightness and color effect at brightness {globalBrightness}.");
		}
	}

	internal static MAGCOLOREFFECT CreateGlobalColorEffect(double globalBrightness, double warmth = 0.0)
	{
		double visualFactor = 1.0;
		warmth = Math.Clamp(warmth, 0.0, 1.0);

		if (globalBrightness < 0.5)
		{
			// Prevent negative numbers from reaching Math.Pow, which causes a NaN crash
			double safeBrightness = Math.Max(0.0, globalBrightness);

			// Normalize the full 0.00 to 0.50 range to a 0.0 to 1.0 scale
			double normalized = safeBrightness / 0.5;

			// Apply an easing exponent to accelerate the initial drop from 50%
			// and slow down the changes near the bottom. 
			double eased = Math.Pow(normalized, 1.5);

			// Map the eased value to the safe linear floor (0.4 to 1.0)
			double linearFactor = 0.05 + (eased * 0.95);

			// Apply the 2.2 gamma curve to map the linear math to human perceptual brightness
			visualFactor = Math.Pow(linearFactor, 2.2);
		}

		float f = (float)visualFactor;
		double dimming = 1.0 - Math.Clamp(globalBrightness, 0.0, 1.0);
		float desaturation = (float)(0.50 * dimming);
		float saturation = 1.0f - desaturation;
		float warmBlueFactor = f * (float)(1.0 - 0.2 * dimming);
		float greenTemperatureFactor = (float)(1.0 - (1.0 - MaximumGreenOutputGain) * warmth);
		float blueTemperatureFactor = (float)(1.0 - (1.0 - MaximumBlueOutputGain) * warmth);
		// Apply the warmth gains to the green and blue output channels.
		float red = 0.2126f * desaturation;
		float green = 0.7152f * desaturation;
		float blue = 0.0722f * desaturation;
		return new MAGCOLOREFFECT
		{
			transform = [
				f * (saturation + red), f * red * greenTemperatureFactor, warmBlueFactor * red * blueTemperatureFactor, 0, 0,
				f * green, f * (saturation + green) * greenTemperatureFactor, warmBlueFactor * green * blueTemperatureFactor, 0, 0,
				f * blue, f * blue * greenTemperatureFactor, warmBlueFactor * (saturation + blue) * blueTemperatureFactor, 0, 0,
				0, 0, 0, 1, 0,
				0, 0, 0, 0, 1
			]
		};
	}

	private void WatchdogTick(object state)
	{
		if (!_isRunning) return;
		try
		{
			foreach (var kvp in _targetGammas)
			{
				double warmth = _targetWarmths.TryGetValue(kvp.Key, out double targetWarmth) ? targetWarmth : 0.0;
				ApplyGamma(kvp.Key, kvp.Value, warmth, force: true);
			}
		}
		finally
		{
			if (_isRunning) _watchdogTimer?.Change(_intervalMs, Timeout.Infinite);
		}
	}

	private void ApplyGamma(string deviceName, double targetGamma, double warmth, bool force = false)
	{
		// Hard floor at 0.5 to respect Windows Driver limits and prevent screen blackouts.
		double hardwareTarget = Math.Max(0.5, Math.Min(1.0, targetGamma));
		double greenGain = SrgbToLinear(1.0 - (1.0 - MaximumGreenOutputGain) * warmth);
		double blueGain = SrgbToLinear(1.0 - (1.0 - MaximumBlueOutputGain) * warmth);

		if (!force
			&& _appliedGammas.TryGetValue(deviceName, out double lastApplied)
			&& Math.Abs(hardwareTarget - lastApplied) < 0.001
			&& _appliedWarmths.TryGetValue(deviceName, out double lastWarmth)
			&& Math.Abs(warmth - lastWarmth) < 0.001)
		{
			return;
		}

		using SafeDcHandle dc = NativeMethods.CreateDC(null, deviceName, null, IntPtr.Zero);
		if (dc.IsInvalid) return;

		lock (_rampLock)
		{
			if (force)
			{
				RAMP currentRamp = new() { Red = new ushort[256], Green = new ushort[256], Blue = new ushort[256] };
				if (NativeMethods.GetDeviceGammaRamp(dc, ref currentRamp))
				{
					ushort expectedRed = (ushort)(hardwareTarget * 65535);
					ushort expectedGreen = (ushort)(LinearToSrgb(SrgbToLinear(hardwareTarget) * greenGain) * 65535);
					ushort expectedBlue = (ushort)(LinearToSrgb(SrgbToLinear(hardwareTarget) * blueGain) * 65535);
					if (Math.Abs(currentRamp.Red[255] - expectedRed) < 256
						&& Math.Abs(currentRamp.Green[255] - expectedGreen) < 256
						&& Math.Abs(currentRamp.Blue[255] - expectedBlue) < 256)
					{
						_appliedGammas[deviceName] = hardwareTarget;
						_appliedWarmths[deviceName] = warmth;
						return; // Hardware matches expected state, skip costly update
					}
				}
			}
			for (int i = 0; i < 256; i++)
			{
				double normalized = i / 255.0;

				double brightnessValue = normalized * hardwareTarget;
				_sharedRamp.Red[i] = (ushort)(brightnessValue * 65535);
				_sharedRamp.Green[i] = (ushort)(LinearToSrgb(SrgbToLinear(brightnessValue) * greenGain) * 65535);
				_sharedRamp.Blue[i] = (ushort)(LinearToSrgb(SrgbToLinear(brightnessValue) * blueGain) * 65535);
			}

			if (NativeMethods.SetDeviceGammaRamp(dc, ref _sharedRamp))
			{
				_appliedGammas[deviceName] = hardwareTarget;
				_appliedWarmths[deviceName] = warmth;
			}
		}
	}

	private static double SrgbToLinear(double value)
	{
		return value <= 0.04045
			? value / 12.92
			: Math.Pow((value + 0.055) / 1.055, 2.4);
	}

	private static double LinearToSrgb(double value)
	{
		value = Math.Clamp(value, 0.0, 1.0);
		return value <= 0.0031308
			? value * 12.92
			: 1.055 * Math.Pow(value, 1.0 / 2.4) - 0.055;
	}

	public void Dispose()
	{
		Stop();
		_watchdogTimer?.Dispose();
		NativeMethods.MagUninitialize();
		GC.SuppressFinalize(this);
	}
}