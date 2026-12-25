// Ported from IcarusII v1.0.0 (MIT License, from_dsp_bwiki-IcarusII). See IcarusII-MIT.txt.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Diagnostics;
using System.Text.RegularExpressions;
using GRID = StorageComponent.GRID;
using IconConfig = UnityEngine.UI.Youthcat.TextIconMapping.IconConfig;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace DspBridge.Tools
{
	internal sealed class OneShotJob : IGameToolJob
	{
		private readonly Func<GameToolJobResult> _build;

		private bool _done;

		public OneShotJob(Func<GameToolJobResult> build)
		{
			_build = build;
		}

		public bool Step(int budgetMs)
		{
			_done = true;
			return true;
		}

		public GameToolJobResult Finish()
		{
			if (!_done)
			{
				return null;
			}
			return _build();
		}
	}
}
