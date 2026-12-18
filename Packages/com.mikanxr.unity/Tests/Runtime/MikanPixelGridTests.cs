using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace MikanXR.Unity.Tests
{
	// The pixel grid mirror: the editor's wiring and layout rules, and a grid object lit from
	// the DMX store. No editor is needed; the client here never connects.
	public class MikanPixelGridTests
	{
		private GameObject _root;
		private MikanClient _client;

		[TearDown]
		public void TearDown()
		{
			if (_root != null)
			{
				Object.Destroy(_root);
				_root = null;
			}
		}

		[TestCase(MikanPixelGridOrigin.UpperLeft, false, new[] { 0, 1, 2, 3, 4, 5 })]
		[TestCase(MikanPixelGridOrigin.UpperLeft, true, new[] { 0, 1, 2, 5, 4, 3 })]
		[TestCase(MikanPixelGridOrigin.UpperRight, false, new[] { 2, 1, 0, 5, 4, 3 })]
		[TestCase(MikanPixelGridOrigin.UpperRight, true, new[] { 2, 1, 0, 3, 4, 5 })]
		[TestCase(MikanPixelGridOrigin.LowerLeft, false, new[] { 3, 4, 5, 0, 1, 2 })]
		[TestCase(MikanPixelGridOrigin.LowerLeft, true, new[] { 5, 4, 3, 0, 1, 2 })]
		[TestCase(MikanPixelGridOrigin.LowerRight, false, new[] { 5, 4, 3, 2, 1, 0 })]
		[TestCase(MikanPixelGridOrigin.LowerRight, true, new[] { 3, 4, 5, 2, 1, 0 })]
		public void WireIndexFollowsTheOriginCornerAndTheWiring(MikanPixelGridOrigin origin, bool zigZag, int[] expected)
		{
			// Three columns by two rows, listed top row first, left to right
			for (int row = 0; row < 2; ++row)
			{
				for (int column = 0; column < 3; ++column)
				{
					Assert.AreEqual(
						expected[row * 3 + column],
						MikanPixelGridLayout.GetPixelWireIndex(column, row, 3, 2, origin, zigZag),
						$"column {column}, row {row}");
				}
			}
		}

		[Test]
		public void WireIndexOutsideTheGridIsRefused()
		{
			Assert.AreEqual(-1, MikanPixelGridLayout.GetPixelWireIndex(3, 0, 3, 2, MikanPixelGridOrigin.UpperLeft, false));
			Assert.AreEqual(-1, MikanPixelGridLayout.GetPixelWireIndex(0, 2, 3, 2, MikanPixelGridOrigin.UpperLeft, false));
			Assert.AreEqual(-1, MikanPixelGridLayout.GetPixelWireIndex(-1, 0, 3, 2, MikanPixelGridOrigin.UpperLeft, false));
		}

		[Test]
		public void PixelsAreCentredWithColumnsRightAndRowsDown()
		{
			var separation = new Vector2(0.04f, 0.05f);

			AssertVector(new Vector3(-0.04f, 0.025f, 0f), MikanPixelGridLayout.GetPixelLocalCenter(0, 0, 3, 2, separation));
			AssertVector(new Vector3(0f, 0.025f, 0f), MikanPixelGridLayout.GetPixelLocalCenter(1, 0, 3, 2, separation));
			AssertVector(new Vector3(0.04f, -0.025f, 0f), MikanPixelGridLayout.GetPixelLocalCenter(2, 1, 3, 2, separation));
		}

		[Test]
		public void AStreamRunsOnIntoTheNextUniverse()
		{
			MikanPixelGridLayout.GetChannelAddress(1, 510, 0, out int universe, out int channel);
			Assert.AreEqual((1, 510), (universe, channel));

			MikanPixelGridLayout.GetChannelAddress(1, 510, 2, out universe, out channel);
			Assert.AreEqual((1, 512), (universe, channel));

			MikanPixelGridLayout.GetChannelAddress(1, 510, 3, out universe, out channel);
			Assert.AreEqual((2, 1), (universe, channel));

			MikanPixelGridLayout.GetChannelAddress(7, 1, 512 * 2 + 5, out universe, out channel);
			Assert.AreEqual((9, 6), (universe, channel));
		}

		[Test]
		public void BoxesAreBuiltOnePerPixelAtThePixelSize()
		{
			var vertices = new List<Vector3>();
			var triangles = new List<int>();
			MikanPixelGridLayout.BuildBoxes(
				3, 2, new Vector3(0.03f, 0.02f, 0.01f), new Vector2(0.04f, 0.05f), vertices, triangles);

			Assert.AreEqual(3 * 2 * 8, vertices.Count);
			Assert.AreEqual(3 * 2 * 36, triangles.Count);

			// The last pixel, column 2 of row 1
			Vector3 min = vertices[5 * 8];
			Vector3 max = vertices[5 * 8];
			for (int corner = 1; corner < 8; ++corner)
			{
				min = Vector3.Min(min, vertices[5 * 8 + corner]);
				max = Vector3.Max(max, vertices[5 * 8 + corner]);
			}
			AssertVector(new Vector3(0.04f, -0.025f, 0f), (min + max) * 0.5f);
			AssertVector(new Vector3(0.03f, 0.02f, 0.01f), max - min);
		}

		[UnityTest]
		public IEnumerator AGridShowsItsChannelsAcrossUniverses()
		{
			MikanRGBPixelGridComponentValues values = CreateValues();
			MikanRGBPixelGridObject grid = CreateGrid(values);
			yield return null;

			Assert.AreEqual(2 * 2 * 8, grid.PixelMesh.vertexCount);
			AssertPixel(grid, 0, Color.black, "nothing sent yet");

			// The grid starts three channels before the end of universe 3, so its second pixel
			// takes the universe's last channel and the first two of universe 4
			var universe3 = new byte[512];
			universe3[508] = 255;
			universe3[509] = 128;
			universe3[510] = 0;
			universe3[511] = 10;
			var universe4 = new byte[] { 20, 30, 40, 50, 60, 70, 80, 90 };
			_client.DMXStore.Apply(CreateData((3, universe3), (4, universe4)));

			AssertPixel(grid, 0, Bytes(255, 128, 0), "column 0, row 0");
			AssertPixel(grid, 1, Bytes(10, 20, 30), "column 1, row 0");
			AssertPixel(grid, 2, Bytes(40, 50, 60), "column 0, row 1");
			AssertPixel(grid, 3, Bytes(70, 80, 90), "column 1, row 1");

			// Serpentine wiring swaps the second row
			values.zig_zag = true;
			grid.OnValuesChanged("zig_zag");
			AssertPixel(grid, 2, Bytes(70, 80, 90), "column 0, row 1, zig zag");
			AssertPixel(grid, 3, Bytes(40, 50, 60), "column 1, row 1, zig zag");

			values.is_disabled = true;
			grid.OnValuesChanged("is_disabled");
			AssertPixel(grid, 0, Color.black, "disabled");

			values.is_disabled = false;
			values.grid_columns = 3;
			grid.OnValuesChanged("grid_columns");
			Assert.AreEqual(3 * 2 * 8, grid.PixelMesh.vertexCount, "rebuilt for the new column count");
			AssertPixel(grid, 0, Bytes(255, 128, 0), "column 0, row 0 after the rebuild");
		}

		[UnityTest]
		public IEnumerator AGridIsHiddenFromMikanRenders()
		{
			MikanRGBPixelGridObject grid = CreateGrid(CreateValues());
			yield return null;

			Assert.IsTrue(grid.IsShown, "shown to the host");

			grid.HideHelpersForRender();
			Assert.IsFalse(grid.IsShown, "hidden for a Mikan render");

			grid.RestoreHelpers();
			Assert.IsTrue(grid.IsShown, "back after the render");

			_client.SetShowPixelGrids(false);
			grid.RefreshVisibility();
			Assert.IsFalse(grid.IsShown, "hidden by the setting");
		}

		private static MikanRGBPixelGridComponentValues CreateValues()
		{
			return new MikanRGBPixelGridComponentValues()
			{
				component_id = 100,
				component_name = "Test grid",
				grid_columns = 2,
				grid_rows = 2,
				dmx_universe = 3,
				dmx_start_channel = 509,
			};
		}

		// A client that never connects: the field is serialized, so it is set before the client wakes
		private MikanRGBPixelGridObject CreateGrid(MikanRGBPixelGridComponentValues values)
		{
			_root = new GameObject("MikanClient (pixel grid test)");
			_root.SetActive(false);
			_client = _root.AddComponent<MikanClient>();
			typeof(MikanClient)
				.GetField("_connectOnStart", BindingFlags.NonPublic | BindingFlags.Instance)
				.SetValue(_client, false);
			_root.SetActive(true);

			var gridObject = new GameObject("Test grid");
			gridObject.transform.SetParent(_root.transform, false);
			var grid = gridObject.AddComponent<MikanRGBPixelGridObject>();
			grid.Bind(_client, MikanSystemNames.RGBPixelGridSystem, values.component_id, values);
			return grid;
		}

		private static MikanDMXData CreateData(params (int universe, byte[] channels)[] universes)
		{
			var data = new MikanDMXData();
			foreach ((int universe, byte[] channels) in universes)
			{
				data.universes.Add(new MikanUniverseDMXData()
				{
					dmx_universe_id = (ushort)universe,
					buffer_format = MikanDMXBufferFormat.DMXUncompressed,
					buffer_data = new List<byte>(channels),
				});
			}
			return data;
		}

		// A color as the grid stores it for the project's color space
		private static Color Bytes(byte red, byte green, byte blue)
		{
			var color = new Color(red / 255f, green / 255f, blue / 255f);
			return QualitySettings.activeColorSpace == ColorSpace.Linear ? color.linear : color;
		}

		private static void AssertPixel(MikanRGBPixelGridObject grid, int pixel, Color expected, string what)
		{
			Color[] colors = grid.PixelMesh.colors;
			for (int corner = 0; corner < 8; ++corner)
			{
				Color actual = colors[pixel * 8 + corner];
				Assert.AreEqual(expected.r, actual.r, 0.002f, what + " red");
				Assert.AreEqual(expected.g, actual.g, 0.002f, what + " green");
				Assert.AreEqual(expected.b, actual.b, 0.002f, what + " blue");
			}
		}

		private static void AssertVector(Vector3 expected, Vector3 actual)
		{
			Assert.AreEqual(expected.x, actual.x, 1e-5f, "x");
			Assert.AreEqual(expected.y, actual.y, 1e-5f, "y");
			Assert.AreEqual(expected.z, actual.z, 1e-5f, "z");
		}
	}
}
