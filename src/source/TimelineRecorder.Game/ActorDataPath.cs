// Anamnesis (MIT): DataPathResolver.DataPaths and DataPathOption.GetHead.
// Host adaptation: retain scalar resource IDs only; no skeleton buffers.
using System;
namespace TimelineRecorder.Game;
public enum DataPaths : short
{
	MidlanderMasculine     = 101,
	MidlanderMasculineNPC  = 104,
	MidlanderFeminine      = 201,
	MidlanderFeminineNPC   = 204,
	HighlanderMasculine    = 301,
	HighlanderMasculineNPC = 304,
	HighlanderFeminine     = 401,
	HighlanderFeminineNPC  = 404,
	ElezenMasculine        = 501,
	ElezenMasculineNPC     = 504,
	ElezenFeminine         = 601,
	ElezenFeminineNPC      = 604,
	MiqoteMasculine        = 701,
	MiqoteMasculineNPC     = 704,
	MiqoteFeminine         = 801,
	MiqoteFeminineNPC      = 804,
	RoegadynMasculine      = 901,
	RoegadynMasculineNPC   = 904,
	RoegadynFeminine       = 1001,
	RoegadynFeminineNPC    = 1004,
	LalafellMasculine      = 1101,
	LalafellMasculineNPC   = 1104,
	LalafellFeminine       = 1201,
	LalafellFeminineNPC    = 1204,
	AuRaMasculine          = 1301,
	AuRaMasculineNPC       = 1304,
	AuRaFeminine           = 1401,
	AuRaFeminineNPC        = 1404,
	HrothgarMasculine      = 1501,
	HrothgarMasculineNPC   = 1504,
	HrothgarFeminine       = 1601,
	HrothgarFeminineNPC    = 1604,
	VieraMasculine         = 1701,
	VieraMasculineNPC      = 1704,
	VieraFeminine          = 1801,
	VieraFeminineNPC       = 1804,
	PadjalMasculine        = 9104,
	PadjalFeminine         = 9204,
}

public readonly record struct ActorDataPath(ushort Path, byte Head)
{
 public bool IsValid => Enum.IsDefined((DataPaths)(short)Path);
		public byte GetHead(byte tribe)
		{
			// 1, 3, 5, 7, 9, 11, 13, 15
			if ((int)tribe % 2 != 0)
			{
				// If highlander
				if (Path == 301 || Path == 401)
					return 0x65;

				return 0x01;
			}

			// 2, 4, 6, 8, 10
			else if ((int)tribe <= 10)
			{
				// If midlander
				if (Path == 101 || Path == 201 || Path == 104)
					return 0x01;

				return 0x65;
			}

			// 12, 14, 16
			else
			{
				// If highlander
				if (Path == 301 || Path == 401)
					return 0xC9;

				return 0x65;
			}
		}
}
