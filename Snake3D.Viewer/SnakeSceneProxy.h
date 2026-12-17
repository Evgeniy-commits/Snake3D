////////////////////////////////////////////////////////////////
//┌─────────────────────────────┐
//│  C# (WPF)— SnakeGame        │  игровая логика, таймер, ввод, счёт
//├─────────────────────────────┤
//│  C++ / CLI — SnakeSceneProxy│  «мост» : управляемый класс - обёртка
//├─────────────────────────────┤
//│  OpenCASCADE(нативный C++)  │  геометрия, STEP - модели, рендер OpenGL
//└─────────────────────────────┘
////////////////////////////////////////////////////////////////////////////

//Ключевая идея : C# ничего не знает про OCCT, OCCT ничего не знает про WPF.
// Посредник — SnakeSceneProxy на C++ / CLI.Это управляемый(ref class) класс, 
// который владеет нативными OCCT - объектами и наружу отдаёт простой 
// API : AddSegment, MoveHead, FollowHead, RemoveCrystalAt и т.д.

//Деление ответственности :

//C# решает где находятся объекты и что происходит(логика игры, физика, коллизии, интерполяция).
//C++ / CLI + OCCT решает как это нарисовать(построение BRep - геометрии, матрицы трансформаций, камера, окно).
//Связка идёт через #pragma comment(lib, ...) — перечисление OCCT - 
// библиотек(TKernel, TKV3d, TKOpenGl, TKBool и т.д.) 
// и #pragma warning(disable: 4263 4264) — подавление предупреждений о том, что деструктор ~SnakeSceneProxy() 
// и финализатор !SnakeSceneProxy() имеют одинаковую сигнатуру
// (в C++ / CLI оба компилируются в Finalize, различаются только семантикой вызова).

#pragma once
#pragma warning(disable: 4263 4264)

// ═══════════════════════════════════════════════════════════════════
// БЛОК 1. INCLUDES
// ═══════════════════════════════════════════════════════════════════

#include "pch.h"
#include <Windows.h>
#include <Standard_Version.hxx>

#include <Aspect_DisplayConnection.hxx>
#include <WNT_Window.hxx>
#include <OpenGl_GraphicDriver.hxx>
#include <V3d_Viewer.hxx>
#include <V3d_View.hxx>
#include <AIS_InteractiveContext.hxx>
#include <AIS_Shape.hxx>
#include <TopoDS_Shape.hxx>
#include <BRepBuilderAPI_MakeEdge.hxx>
#include <BRepBuilderAPI_MakeFace.hxx>
#include <BRepPrimAPI_MakeBox.hxx>
#include <BRepPrimAPI_MakeCylinder.hxx>
#include <BRepPrimAPI_MakeSphere.hxx>
#include <BRepAlgoAPI_Fuse.hxx>
#include <BRepBndLib.hxx>
#include <NCollection_Haft.h>
#include <gp_Ax2.hxx>
#include <gp_Vec.hxx>
#include <gp_Pnt.hxx>
#include <gp_XYZ.hxx>
#include <vector>
#include <cmath>
#include <Graphic3d_Camera.hxx>
#include <STEPControl_Reader.hxx>
#include <IFSelect_ReturnStatus.hxx>
#include <BRepBuilderAPI_Transform.hxx>
#include <BRepPrimAPI_MakeTorus.hxx>

#include <V3d_AmbientLight.hxx>
#include <V3d_DirectionalLight.hxx>

#include <chrono>

//Строим звезды
#include <BRep_Builder.hxx>
#include <TopoDS_Compound.hxx>
#include <random>


//Подсветка ячеек
#include <BRepBuilderAPI_MakePolygon.hxx>
#include <map>

//Для модельки корабля
#include <NCollection_DataMap.hxx>
#include <gp_Trsf.hxx>

//Super кристаллы - оболочка
#include <gp_Circ.hxx>

#include <vcclr.h>
#include <msclr/marshal.h>
#include <msclr/marshal_cppstd.h>

//Полигональность
#include <TopExp_Explorer.hxx>      // TopExp_Explorer
#include <TopoDS.hxx>               // TopoDS::Face  
#include <TopoDS_Face.hxx>          // тип TopoDS_Face
#include <TopAbs_ShapeEnum.hxx>     // TopAbs_FACE
#include <BRep_Tool.hxx>            // BRep_Tool::Triangulation
#include <Poly_Triangulation.hxx>   // Handle(Poly_Triangulation), NbTriangles

#pragma comment(lib, "TKernel.lib")
#pragma comment(lib, "TKMath.lib")
#pragma comment(lib, "TKBRep.lib")
#pragma comment(lib, "TKXSBase.lib")
#pragma comment(lib, "TKService.lib")
#pragma comment(lib, "TKV3d.lib")
#pragma comment(lib, "TKOpenGl.lib")
#pragma comment(lib, "TKPrim.lib")
#pragma comment(lib, "TKBool.lib")
#pragma comment(lib, "TKTopAlgo.lib")
#pragma comment(lib, "TKBO.lib")
#pragma comment(lib, "user32.lib")
#pragma comment(lib, "TKDESTEP.lib")
#pragma comment(lib, "TKShHealing.lib")


using namespace System;
using namespace System::Runtime::InteropServices;

namespace
{
	int CountAlive(const std::vector<Handle(AIS_Shape)>* v);   // forward declaration
	const int    LabRingCount = 10;    // было 6
	const double LabOuterR = 5.0;   // радиус тора (труба кольца)
	const double LabTubeR = 0.6;   // толщина самой трубы — проход ~4.4, стало шире
	const double LabSpacing = 9.0;   // было 6
	const double LabBendR = 45.0;  // радиус изгиба коридора: больше — плавнее
}

namespace Snake3DViewer
{
	public ref class SnakeSceneProxy
	{
	private:
		// ═══════════════════════════════════════════════════════════════
		// БЛОК 2. ПОЛЯ КЛАССА
		// ═══════════════════════════════════════════════════════════════

		// ── 2.1 OCCT-хендлы: рендер-инфраструктура и свет ──
		//Управляемый класс нельзя хранить напрямую в полях нативные объекты — 
		//сборщик мусора может переместить объект в памяти, а нативный указатель 
		//«не узнает» об этом.Поэтому здесь используется NCollection_Haft — 
		//обёртка OCCT, которая хранит указатель на хендл в куче и не даёт 
		//GC двигать сам хендл :
		NCollection_Haft<Handle(V3d_Viewer)> _viewer;
		NCollection_Haft<Handle(V3d_View)> _view;
		NCollection_Haft<Handle(AIS_InteractiveContext)> _aisContext;
		NCollection_Haft<Handle(OpenGl_GraphicDriver)> _graphicDriver;
		// Направленный свет «солнце» — сверху-позади-сбоку относительно корабля.
		// Направление обновляется в SetOrientation вместе с курсом змейки.
		NCollection_Haft<Handle(V3d_DirectionalLight)> _sunLight;

		// ── 2.2 Камера и ориентация ──
		double _dirX, _dirY, _dirZ;
		double _upX, _upY, _upZ;

		double _camEyeX = 0, _camEyeY = 0, _camEyeZ = 0;
		double _camDirX = 0, _camDirY = 1, _camDirZ = 0;

		//Для камеры
		int _viewMode = 0; // 0 = вид следования (дефолт), 1 = вид из кабины

		// ── 2.3 Константы (модельные и стилевые) ──
		static const double WallThickness = 1.0;
		static const double WallTransparency = 0.75;
		static const double HighlightLift = 0.02;
		static const double HighlightTranspMax = 0.85;
		static const double HighlightTranspMin = 0.20;
		static const int ModelTail = 1;
		static const int ModelCrystal = 2;
		static const int ModelMine = 4;

		// 2.3.1 Огонь
		static const int ModelGunL = 11;
		static const int ModelGunR = 12;
		static const int ModelProjectile = 13;
		static const int ModelWeapon = 14;

		// ── 2.4 Змейка (голова + хвост) ──
		// Нативные указатели на векторы 
		std::vector<Handle(AIS_Shape)>* _snakeSegments;
		std::vector<gp_Pnt>* _basePositions;
		std::vector<gp_Pnt>* _positions;
		std::vector<gp_Vec>* _segmentDirs;
		std::vector<gp_Pnt>* _segApplied;      // последняя реально применённая позиция

		// ── Culling: сегменты вне конуса камеры Erase'ятся и Display'ятся при входе.
		// _segVisible — сейчас ли шейп на сцене.
		// _segManualHide — был явный HideSegment (голова корабля, кабина).
		// Такие НЕ показываем никогда, даже в конусе.
		std::vector<bool>* _segVisible;
		std::vector<bool>* _segManualHide;

		// Диагностика [Cull]: сколько Erase/Display за секунду
		int _cullErased, _cullShown;
		long _cullLastMs = 0;

		double _segAppliedSpin = -1e9;
		double _camDebt = 0.0;   // накопленный за последние кадры угол поворота камеры
		double _headAppliedX = 1e9, _headAppliedY = 1e9, _headAppliedZ = 1e9;
		double _headAppliedDirX = 1e9, _headAppliedDirY = 1e9, _headAppliedDirZ = 1e9;

		//Для STEP
		TopoDS_Shape* _headModel;

		// ── 2.5 Корабль: части, подгоночные трансформации, двигатель ──
		NCollection_DataMap<int, Handle(AIS_Shape)>* _shipParts;
		NCollection_DataMap<int, gp_Trsf>* _fitTrsf;
		NCollection_Haft<Handle(AIS_Shape)> _enginePart;
		double _engineGlowR = 0.30, _engineGlowG = 0.55, _engineGlowB = 1.0;
		// ── цвет хвоста: дефолт = прежний зелёный ──
		double _tailR = 0.45, _tailG = 0.95, _tailB = 0.45;

		// ── 2.6 Кристаллы (обычные) ──
		std::vector<Handle(AIS_Shape)>* _crystals;
		std::vector<gp_Pnt>* _crystalBase;
		// Малые ореолы обычных кристаллов: индекс совпадает с индексом кристалла.
		std::vector<Handle(AIS_Shape)>* _crystalHalos;

		std::vector<bool>* _crystalsVisible;
		std::vector<bool>* _crystalHalosVisible;

		// ── 2.7 Супер-кристаллы ──
		std::vector<Handle(AIS_Shape)>* _superCrystals;
		std::vector<gp_Pnt>* _superBase;
		std::vector<Handle(AIS_Shape)>* _superSpheres;

		// ── 2.8 Щиты ──
		// Щит: одна штука на арене, модель (id 9) либо fallback-сфера.
		// Оболочка — клетка из трёх кругов, как у супер-кристалла, но в своём цвете.
		std::vector<Handle(AIS_Shape)>* _shields;
		std::vector<gp_Pnt>* _shieldBase;
		std::vector<Handle(AIS_Shape)>* _shieldShells;
		// Ореол корабля при активной защите: каркас из кругов, ставится кадром PlaceShip.
		NCollection_Haft<Handle(AIS_Shape)> _shipShield;
		bool _shipShieldOn = false;

		//боты
		// Ореолы ботов: по щиту и бусту на каждый корабль (3 слота).
		// Тот же механизм владения, что у _shields/_boosts
		std::vector<Handle(AIS_Shape)>* _botShieldHalo;
		std::vector<Handle(AIS_Shape)>* _botBoostHalo;

		// ── 2.8.1 Ускорение ──
		std::vector<Handle(AIS_Shape)>* _boosts;
		std::vector<gp_Pnt>* _boostBase;
		std::vector<Handle(AIS_Shape)>* _boostShells;
		NCollection_Haft<Handle(AIS_Shape)> _shipBoost;
		bool _shipBoostOn = false;
		double _boostGlowR = 0.95, _boostGlowG = 0.30, _boostGlowB = 1.0;

		// ── 2.9 Мины ──
		std::vector<Handle(AIS_Shape)>* _mines;
		std::vector<bool>* _minesVisible;
		std::vector<gp_Pnt>* _mineBase;
		std::vector<Handle(AIS_Shape)>* _mineFree;   // пул переиспользуемых мин

		//-- Лабиринт -- 
		std::vector<Handle(AIS_Shape)>* _labRings;   // кольца коридора
		std::vector<gp_Pnt>* _labPts;				 // центры колец: осевая ломаная для детектора
		gp_Ax2* _labAxis;							 // ось коридора: вход + направление
		std::map<int, int>* _labState;			 // id сущности → пройденная глубина
		bool _labOpen = false;
		int _labRingTotal = 0;

		// ── Портал перехода: параллельный набор, оружие не трогает ──
		std::vector<Handle(AIS_Shape)>* _portalRings = new std::vector<Handle(AIS_Shape)>();
		std::vector<gp_Pnt>* _portalPts = new std::vector<gp_Pnt>();
		bool _portalOpen = false;
		int _portalRingTotal = 0;
		std::map<int, int>* _portalState = new std::map<int, int>();


		array<bool>^ _cockpitHidden;
		array<double>^ _cockpitTrLast;
		// Слоты, скрытые намеренно (HideSegment): CockpitHide их не показывает
		// и RestoreCockpitHidden не возвращает — корабль остаётся чистым.
		// -1 — свободная ячейка, индексы докидываются по мере регистрации
		array<int>^ _cockpitPinned = gcnew array<int>(16);
		int _cockpitPinnedCount = 0;


		// ── 2.10 Загруженные STEP-модели (индексы kind) ──
		std::vector<TopoDS_Shape*>* _models;            // 0=голова, 1=хвост, 2=кристалл, 4=мина

		// ── 2.11 Декорации арены: стены, сетка, звёзды, подсветка границы ──
		std::vector<Handle(AIS_Shape)>* _walls;
		std::vector<Handle(AIS_Shape)>* _grid;
		// Звёздное небо: три групповых компаунда по яркости ──
		std::vector<Handle(AIS_Shape)>* _stars;
		//Режим «без стен»: подсветка ячеек границы
		// Кэш подсвеченных ячеек: ключ → грань. Грань создаётся один раз,
		// дальше только Display/Erase — дешёвые операции.
		std::map<long long, Handle(AIS_Shape)>* _highlights;
		std::map<long long, double>* _highlightLevels;   // уровни подсветки (guard)

		double _arenaHalf;  // половина арены (границы подсветки)
		double _cellSize;   // шаг сетки = размер ячейки

		double _halfExtent = 50.0;

		// ── 2.12 Анимация ──
		double _spinAngle = 0.0;
		int _spinFrame = 0;							// счётчик кадров: порционное обновление кристаллов
		static constexpr double SpinSpeed = 3.0;

		// Диагностика: сколько SetLocalTransformation выполнено за секунду, по категориям
		int _dbgTrsfCrystal = 0;
		int _dbgTrsfMine = 0;
		int _dbgTrsfSeg = 0;
		int _dbgTrsfOther = 0;
		int _frameDirty = 0;   // счётчик изменений сцены за кадр
		System::DateTime _dbgTrsfLast = System::DateTime::UtcNow;
				
		// ── 2.13 Снаряды, дула пушек, прицел, пикап оружия ──
		// Снаряды: плотные векторы — C# владеет индексами, RemoveProjectileAt
		// делает erase, как у кристаллов и мин. Позиции храним сами:
		// снаряду не нужен «базовый» центрированный ноль — фолбэк-болт
		// строится вокруг нуля, переносит его трансформация.
		std::vector<Handle(AIS_Shape)>* _projectiles;
		std::vector<gp_Pnt>* _projectilePos;
		std::vector<gp_Vec>* _projectileDirs;
		std::vector<gp_Pnt>* _projApplied;   // последняя применённая позиция (guard)

		//Цвет по умолчанию: меняет кастомайзер.
		double _projR = 1.00, _projG = 0.72, _projB = 0.20;

		// Дуло: gunId → локальная точка вылета в системе координат ПУШКИ.
		// Задаёт C# через SetMuzzleOffset, мировую точку считает
		// GetMuzzleWorld (кадр корабля × подгонка × офсет).
		// Это конфиг, а не объекты сцены: ClearScene его НЕ трогает —
		// как _fitTrsf, он выставляется один раз из конструктора игры.
		std::map<int, gp_XYZ>* _muzzleLocal;
		std::map<int, double>* _gunScale;

		// Прицел: одно кольцо на арене, ставится и гоняется кадром.
		// Кэш-схема как у ореола корабля: один объект, только трансформация.
		NCollection_Haft<Handle(AIS_Shape)> _crosshair;
		bool _crosshairOn = false;

		// Пикап оружия: одна штука на арене, модель (id 14) либо fallback-сфера.
		// Оболочка — сфера + клетка из кругов, как у щита и буста, в своём цвете.
		std::vector<Handle(AIS_Shape)>* _weapons;
		std::vector<gp_Pnt>* _weaponBase;
		std::vector<Handle(AIS_Shape)>* _weaponShells;

		bool _cullEnabled = true;
		int _haloLayer = -1;   // отдельный слой ореолов: без записи глубины

	public:
		// ═══════════════════════════════════════════════════════════════
		// БЛОК 3. ЖИЗНЕННЫЙ ЦИКЛ: конструктор, деструктор, финализатор
		// ═══════════════════════════════════════════════════════════════
		//Доступ через скобки: _viewer() = new V3d_Viewer(...) — 
		//это разыменование хафта (получение ссылки на сам Handle).

		SnakeSceneProxy()
		{
			_viewer() = NULL;
			_view() = NULL;
			_aisContext() = NULL;
			_graphicDriver() = NULL;
			_snakeSegments = new std::vector<Handle(AIS_Shape)>();
			_walls = new std::vector<Handle(AIS_Shape)>();
			_grid = new std::vector<Handle(AIS_Shape)>();
			_highlights = new std::map<long long, Handle(AIS_Shape)>();
			_highlightLevels = new std::map<long long, double>();
			_stars = new std::vector<Handle(AIS_Shape)>();
			_basePositions = new std::vector<gp_Pnt>();
			_positions = new std::vector<gp_Pnt>();
			_segApplied = new std::vector<gp_Pnt>();
			_segVisible = new std::vector<bool>();
			_segManualHide = new std::vector<bool>();
			_crystals = new std::vector<Handle(AIS_Shape)>();
			_crystalBase = new std::vector<gp_Pnt>();
			_superCrystals = new std::vector<Handle(AIS_Shape)>();
			_superSpheres = new std::vector<Handle(AIS_Shape)>();
			_superBase = new std::vector<gp_Pnt>();
			_mines = new std::vector<Handle(AIS_Shape)>();
			_crystalsVisible = new std::vector<bool>();
			_crystalHalosVisible = new std::vector<bool>();
			_minesVisible = new std::vector<bool>();
			_mineBase = new std::vector<gp_Pnt>();
			_mineFree = new std::vector<Handle(AIS_Shape)>();
			_models = new std::vector<TopoDS_Shape*>();
			_segmentDirs = new std::vector<gp_Vec>();

			_shields = new std::vector<Handle(AIS_Shape)>();
			_shieldBase = new std::vector<gp_Pnt>();
			_shieldShells = new std::vector<Handle(AIS_Shape)>();
			_crystalHalos = new std::vector<Handle(AIS_Shape)>();
			_shipShield() = NULL;

			_labRings = new std::vector<Handle(AIS_Shape)>();
			_labPts = new std::vector<gp_Pnt>();
			_labAxis = new gp_Ax2();
			_labState = new std::map<int, int>();
			_labOpen = false;

			_boosts = new std::vector<Handle(AIS_Shape)>();
			_boostBase = new std::vector<gp_Pnt>();
			_boostShells = new std::vector<Handle(AIS_Shape)>();
			_shipBoost() = NULL;

			_dirX = 0.0;  _dirY = 1.0;  _dirZ = 0.0;
			_upX = 0.0;   _upY = 0.0;   _upZ = 1.0;

			_headModel = nullptr;
			_shipParts = new NCollection_DataMap<int, Handle(AIS_Shape)>();
			_fitTrsf = new NCollection_DataMap<int, gp_Trsf>();

			_projectiles = new std::vector<Handle(AIS_Shape)>();
			_projectilePos = new std::vector<gp_Pnt>();
			_projectileDirs = new std::vector<gp_Vec>();
			_projApplied = new std::vector<gp_Pnt>();
			_muzzleLocal = new std::map<int, gp_XYZ>();
			_gunScale = new std::map<int, double>();
			_weapons = new std::vector<Handle(AIS_Shape)>();
			_weaponBase = new std::vector<gp_Pnt>();
			_weaponShells = new std::vector<Handle(AIS_Shape)>();

			// Ореолы ботов: три пустых слота под каждого бота
			const int kMaxBotSlots = 32;
			_botShieldHalo = new std::vector<Handle(AIS_Shape)>(kMaxBotSlots);
			_botBoostHalo = new std::vector<Handle(AIS_Shape)>(kMaxBotSlots);
		}

		//Под капотом:

		//~SnakeSceneProxy() — это реализация IDisposable.Dispose().
		//Вызывается детерминированно(using или Dispose() из C#).
		// 
		//!SnakeSceneProxy() — настоящий финализатор, его вызовет GC в недетерминированный
		//момент, уже в потоке финализации, когда прокси доберут в очереди сборщика.
		// 
		//В финализаторе нельзя трогать managed - объекты(например, System::Console) — 
		//они могут быть уже собраны.Здесь оба метода делают только delete нативных указателей — это правильно.
		// 
		//Типичная ошибка новичка — забыть delete в финализаторе : тогда утечка нативной памяти 
		//при пропуске Dispose.Здесь паттерн соблюдён(кроме _walls, _snakeSegments и т.п., 
		//которые в финализаторе действительно освобождаются).
		// 
		//Нативные STL - контейнеры(std::vector<...>*) — обычные указатели в неуправляемой куче, 
		//их нужно удалять вручную, что и делается в обоих методах.

		~SnakeSceneProxy()
		{
			delete _snakeSegments;
			delete _walls;
			delete _grid;   _grid = nullptr;
			delete _highlights;   _highlights = nullptr;
			delete _highlightLevels;   _highlightLevels = nullptr;
			delete _stars;   _stars = nullptr;
			delete _basePositions; _basePositions = nullptr;
			delete _positions; _positions = nullptr;
			delete _segApplied; _segApplied = nullptr;
			delete _segVisible; _segVisible = nullptr;
			delete _segManualHide; _segManualHide = nullptr;

			delete _headModel; _headModel = nullptr;

			delete _crystals; _crystals = nullptr;
			delete _crystalsVisible; _crystalsVisible = nullptr;
			delete _crystalHalosVisible; _crystalHalosVisible = nullptr;
			delete _superCrystals; _superCrystals = nullptr;
			delete _superSpheres; _superSpheres = nullptr;

			delete _shields;        _shields = nullptr;
			delete _shieldBase;     _shieldBase = nullptr;
			delete _shieldShells;   _shieldShells = nullptr;
			delete _crystalHalos;   _crystalHalos = nullptr;

			delete _boosts;			_boosts = nullptr;
			delete _boostBase;		_boostBase = nullptr;
			delete _boostShells;	_boostShells = nullptr;			

			for (auto* m : *_models) delete m;
			delete _models;        _models = nullptr;
			delete _crystalBase;   _crystalBase = nullptr;
			delete _superBase;	   _superBase = nullptr;
			delete _mines;         _mines = nullptr;
			delete _minesVisible; _minesVisible = nullptr;
			delete _mineBase;      _mineBase = nullptr;
			delete _mineFree;      _mineFree = nullptr;
			delete _segmentDirs;   _segmentDirs = nullptr;
			delete _shipParts;	   _shipParts = nullptr;
			delete _fitTrsf;	   _fitTrsf = nullptr;

			delete _projectiles;    _projectiles = nullptr;
			delete _projectilePos;  _projectilePos = nullptr;
			delete _projectileDirs; _projectileDirs = nullptr;
			delete _projApplied;	_projApplied = nullptr;
			delete _muzzleLocal;    _muzzleLocal = nullptr;
			delete _gunScale;		_gunScale = nullptr;
			delete _weapons;        _weapons = nullptr;
			delete _weaponBase;     _weaponBase = nullptr;
			delete _weaponShells;   _weaponShells = nullptr;

			delete _labRings;		_labRings = nullptr;
			delete _labPts;			_labPts = nullptr;
			delete _labAxis;		_labAxis = nullptr;
			delete _labState;		_labState = nullptr;
						
			delete _botShieldHalo;		_botShieldHalo = nullptr;
			delete _botBoostHalo;		_botBoostHalo = nullptr;
		}

		!SnakeSceneProxy()
		{
			delete _snakeSegments;
			delete _walls;
			delete _grid;   _grid = nullptr;
			delete _highlights;   _highlights = nullptr;
			delete _highlightLevels;   _highlightLevels = nullptr;
			delete _stars;   _stars = nullptr;
			delete _basePositions; _basePositions = nullptr;
			delete _positions; _positions = nullptr;
			delete _segApplied; _segApplied = nullptr;
			delete _segVisible; _segVisible = nullptr;
			delete _segManualHide; _segManualHide = nullptr;

			delete _headModel; _headModel = nullptr;

			delete _crystals; _crystals = nullptr;
			delete _crystalsVisible; _crystalsVisible = nullptr;
			delete _crystalHalosVisible; _crystalHalosVisible = nullptr;
			delete _superCrystals; _superCrystals = nullptr;
			delete _superSpheres; _superSpheres = nullptr;

			delete _shields;        _shields = nullptr;
			delete _shieldBase;     _shieldBase = nullptr;
			delete _shieldShells;   _shieldShells = nullptr;
			delete _crystalHalos;   _crystalHalos = nullptr;

			delete _boosts;			_boosts = nullptr;
			delete _boostBase;		_boostBase = nullptr;
			delete _boostShells;	_boostShells = nullptr;

			for (auto* m : *_models) delete m;
			delete _models;        _models = nullptr;
			delete _crystalBase;   _crystalBase = nullptr;
			delete _superBase;	   _superBase = nullptr;
			delete _mines;         _mines = nullptr;
			delete _minesVisible; _minesVisible = nullptr;
			delete _mineBase;      _mineBase = nullptr;
			delete _mineFree;      _mineFree = nullptr;
			delete _segmentDirs;   _segmentDirs = nullptr;
			delete _shipParts;	   _shipParts = nullptr;
			delete _fitTrsf;	   _fitTrsf = nullptr;

			delete _projectiles;    _projectiles = nullptr;
			delete _projectilePos;  _projectilePos = nullptr;
			delete _projectileDirs; _projectileDirs = nullptr;
			delete _projApplied;	_projApplied = nullptr;
			delete _muzzleLocal;    _muzzleLocal = nullptr;
			delete _gunScale;		_gunScale = nullptr;
			delete _weapons;        _weapons = nullptr;
			delete _weaponBase;     _weaponBase = nullptr;
			delete _weaponShells;   _weaponShells = nullptr;

			delete _labRings;  _labRings = nullptr;
			delete _labPts;	   _labPts = nullptr;
			delete _labAxis;   _labAxis = nullptr;
			delete _labState;  _labState = nullptr;

			delete _botShieldHalo;		_botShieldHalo = nullptr;
			delete _botBoostHalo;		_botBoostHalo = nullptr;
		}


		void SetCullEnabled(bool on) { _cullEnabled = on; }
		// ═══════════════════════════════════════════════════════════════
		// БЛОК 4. ЗАГРУЗКА STEP-МОДЕЛЕЙ
		// ═══════════════════════════════════════════════════════════════

		TopoDS_Shape* GetModel(int kind)
		{
			if (kind < 0 || (int)_models->size() <= kind) return nullptr;
			return (*_models)[kind];
		}

		//Методы LoadStepModel(path, kind, targetSize) и LoadHeadModel(path, targetRadius) 
		//решают одну задачу : привести произвольную CAD - модель к единому «игровому» 
		//масштабу и ориентации.
		//kind: 1=хвост, 2=кристалл, 4=мина, 8=супер-кристалл. targetSize — габарит модели в единицах 
		//арены.
		bool LoadStepModel(System::String^ path, int kind, double targetSize)
		{
			if (kind < 0 || kind > 20) return false;

			msclr::interop::marshal_context ctx;
			std::string nativePath = ctx.marshal_as<std::string>(path);

			//1. Чтение: STEPControl_Reader::ReadFile → TransferRoots() — STEP - 
			// файл это иерархия корневых сущностей; после переноса все собранные 
			// формы доступны через NbShapes(), OneShape() склеивает их в одну 
			// TopoDS_Shape.
			STEPControl_Reader reader;
			if (reader.ReadFile(nativePath.c_str()) != IFSelect_RetDone) return false;
			reader.TransferRoots();
			if (reader.NbShapes() < 1) return false;

			TopoDS_Shape raw = reader.OneShape();

			//2. Габариты: BRepBndLib::Add(shape, box) строит осеориентированный 
			// bounding box.Из него берём максимальный размер по осям — 
			// это «диагональ» модели.
			Bnd_Box box;
			BRepBndLib::Add(raw, box);
			Standard_Real xmin, ymin, zmin, xmax, ymax, zmax;
			box.Get(xmin, ymin, zmin, xmax, ymax, zmax);

			double dx = xmax - xmin, dy = ymax - ymin, dz = zmax - zmin;
			double maxDim = (std::max)(dx, (std::max)(dy, dz));
			if (maxDim < 1e-9) return false;

			//3. Масштабирование: scale = targetSize / maxDim — модель вписывается 
			// в заданный габарит арены.Например, кристалл получает габарит 3.0, 
			// мина — 1.5, голова — длину, равную 4 × радиус 
			// сегмента(как у старой капсулы, чтобы игровой радиус коллизии совпал 
			// с визуальным).
			double scale = targetSize / maxDim;

			//4. Центрирование: Транформацией gp_Trsf::SetTranslation(gp_Vec(c, gp_Pnt(0, 0, 0))) 
			// центр bbox переносится в начало координат.Это критично : дальше все 
			// вращения идут вокруг нуля, и модель крутится на месте, а не по орбите.
			// центр в начало координат — трансформы потом работают вокруг нуля
			gp_Pnt c((xmin + xmax) / 2.0, (ymin + ymax) / 2.0, (zmin + zmax) / 2.0);
			gp_Trsf toOrigin;
			toOrigin.SetTranslation(gp_Vec(c, gp_Pnt(0, 0, 0)));
			TopoDS_Shape shaped = BRepBuilderAPI_Transform(raw, toOrigin, Standard_True).Shape();

			gp_Trsf scaler;
			scaler.SetScale(gp_Pnt(0, 0, 0), scale);
			shaped = BRepBuilderAPI_Transform(shaped, scaler, Standard_True).Shape();

			while ((int)_models->size() <= kind) _models->push_back(nullptr);
			delete (*_models)[kind];
			(*_models)[kind] = new TopoDS_Shape(shaped);
			return true;
		}

		// Загрузка части корабля БЕЗ нормализации и центрирования.
		// Части смоделированы в одной сборке: общий масштаб и общий ноль,
		// поэтому трогаем только единый uniformScale (если вся сборка мала/велика).
		bool LoadShipPart(System::String^ path, int id, double uniformScale)
		{
			msclr::interop::marshal_context ctx;
			std::string nativePath = ctx.marshal_as<std::string>(path);

			STEPControl_Reader reader;
			if (reader.ReadFile(nativePath.c_str()) != IFSelect_RetDone) return false;
			reader.TransferRoots();
			if (reader.NbShapes() < 1) return false;

			TopoDS_Shape shaped = reader.OneShape();

			// Единый масштаб на ВСЕ части — пропорции сборки сохраняются.
			// uniformScale = 1.0 — геометрия без изменений.
			if (std::abs(uniformScale - 1.0) > 1e-9)
			{
				gp_Trsf scaler;
				scaler.SetScale(gp_Pnt(0, 0, 0), uniformScale);
				shaped = BRepBuilderAPI_Transform(shaped, scaler, Standard_True).Shape();
			}

			while ((int)_models->size() <= id) _models->push_back(nullptr);
			delete (*_models)[id];
			(*_models)[id] = new TopoDS_Shape(shaped);

			(*_gunScale)[id] = uniformScale;
			return true;
		}

		// Центрирует СБОРКУ целиком: общий bbox всех частей → в ноль.
		// Вращения корабля идут вокруг локального нуля, поэтому геометрия обязана
		// быть собрана вокруг него — иначе при поворотах части «орбитят» (джиттер).
		// Тот же приём, что в LoadStepModel, но один сдвиг на всю сборку,
		// а не по одному на часть.
		bool CenterShipAssembly(int firstId, int count)
		{
			Bnd_Box box;
			bool any = false;
			for (int i = 0; i < count; ++i)
			{
				TopoDS_Shape* m = GetModel(firstId + i);
				if (m == nullptr) continue;
				BRepBndLib::Add(*m, box);
				any = true;
			}
			if (!any) return false;

			Standard_Real xmin, ymin, zmin, xmax, ymax, zmax;
			box.Get(xmin, ymin, zmin, xmax, ymax, zmax);
			gp_Pnt c((xmin + xmax) / 2.0, (ymin + ymax) / 2.0, (zmin + zmax) / 2.0);

			gp_Trsf toOrigin;
			toOrigin.SetTranslation(gp_Vec(c, gp_Pnt(0, 0, 0)));

			for (int i = 0; i < count; ++i)
			{
				TopoDS_Shape* m = GetModel(firstId + i);
				if (m == nullptr) continue;
				*m = BRepBuilderAPI_Transform(*m, toOrigin, Standard_True).Shape();
			}
			return true;
		}

		bool LoadHeadModel(System::String^ path, double targetRadius)
		{
			msclr::interop::marshal_context ctx;
			std::string nativePath = ctx.marshal_as<std::string>(path);

			STEPControl_Reader reader;
			if (reader.ReadFile(nativePath.c_str()) != IFSelect_RetDone)
				return false;

			reader.TransferRoots();
			if (reader.NbShapes() < 1)
				return false;

			TopoDS_Shape raw = reader.OneShape();

			//габариты
			Bnd_Box box;
			BRepBndLib::Add(raw, box);
			Standard_Real xmin, ymin, zmin, xmax, ymax, zmax;
			box.Get(xmin, ymin, zmin, xmax, ymax, zmax);

			double lenY = ymax - ymin;
			if (lenY < 1e-9)
				return false;

			// длина головы = 4 * radius, как у старой капсулы
			double scale = (targetRadius * 4.0) / lenY;

			// центр в начало координат
			gp_Pnt c((xmin + xmax) / 2.0, (ymin + ymax) / 2.0, (zmin + zmax) / 2.0);
			gp_Trsf toOrigin;
			toOrigin.SetTranslation(gp_Vec(c, gp_Pnt(0, 0, 0)));

			TopoDS_Shape centered = BRepBuilderAPI_Transform(raw, toOrigin, Standard_True).Shape();

			gp_Trsf scaler;
			scaler.SetScale(gp_Pnt(0, 0, 0), scale);
			TopoDS_Shape scaled = BRepBuilderAPI_Transform(centered, scaler, Standard_True).Shape();

			//Переориентация головы.SetRotation(gp_Ax1(O, gp_Dir(0, 0, 1)), -π / 2) — 
			// поворот вокруг Z, чтобы продольная ось модели совпала с осью полёта 
			// Y(в игре _forward = (0, 1, 0)).
			gp_Trsf reorient;
			reorient.SetRotation(gp_Ax1(gp_Pnt(0, 0, 0), gp_Dir(0, 0, 1)), -M_PI / 2.0);
			scaled = BRepBuilderAPI_Transform(scaled, reorient, Standard_True).Shape();

			delete _headModel;
			_headModel = new TopoDS_Shape(scaled);
			return true;
		}

		// ═══════════════════════════════════════════════════════════════
		// БЛОК 5. ИНИЦИАЛИЗАЦИЯ СЦЕНЫ
		// ═══════════════════════════════════════════════════════════════

		//Инициализация 3д сцены - построение графической иерархии.
		bool Initialize(System::IntPtr windowHandle)
		{
			try
			{
				Handle(Aspect_DisplayConnection) dispCon;
				_graphicDriver() = new OpenGl_GraphicDriver(dispCon);  //Рендер OpenGL

				_viewer() = new V3d_Viewer(_graphicDriver());          //Сцена
				// Свет: headlight + солнце + заполняющий
				_viewer()->SetDefaultLights();
				_viewer()->SetLightOn();

				// «Солнце»: сверху-позади относительно корабля — луч летит в −Y и −Z,
				// значит источник стоит со стороны +Y/+Z. Направление обновляет SetOrientation.
				Handle(V3d_DirectionalLight) sun = new V3d_DirectionalLight(gp_Dir(0.0, -1.0, -1.2));
				sun->SetColor(Quantity_Color(1.0, 0.95, 0.85, Quantity_TOC_RGB)); // тёплый
				sun->SetIntensity(1.0);
				_viewer()->AddLight(sun);
				_viewer()->SetLightOn(sun);

				//// Заполняющий: с обратной стороны (снизу-спереди), слабый и холодный —
				//// подсвечивает то, что солнце оставило в тени. Замена амбиенту.
				Handle(V3d_DirectionalLight) fill = new V3d_DirectionalLight(gp_Dir(0.0, 1.0, 0.5));
				fill->SetColor(Quantity_Color(0.35, 0.38, 0.45, Quantity_TOC_RGB));
				fill->SetIntensity(0.4);
				_viewer()->AddLight(fill);
				_viewer()->SetLightOn(fill);

				_view() = _viewer()->CreateView();                     //Вьюпорт

				//Привязка к HWND
				//WNT_Window — обёртка над существующим HWND(панель WPF через WindowsFormsHost 
				//или WinForms Panel).OCCT не создаёт своё окно, а рисует прямо в 
				//клиентскую область чужого окна.wntWindow->Map() нужен, 
				//чтобы OCCT знал, что окно видимо.
				Handle(WNT_Window) wntWindow = new WNT_Window(reinterpret_cast<HWND>(windowHandle.ToPointer()));
				_view()->SetWindow(wntWindow);
				if (!wntWindow->IsMapped()) wntWindow->Map();

				//Менеджер отображения
				//AIS_InteractiveContext — центральный менеджер : хранит все 
				//отображаемые объекты, их цвета, режимы, выделение.
				//Именно через него идут все Display / Erase / Redisplay.
				_aisContext() = new AIS_InteractiveContext(_viewer());
				
				
				// Настройка камеры: перспективная проекция, угол обзора 45 градусов
				_view()->Camera()->SetProjectionType(Graphic3d_Camera::Projection_Perspective);
				_view()->Camera()->SetFOVy(45.0);

				// Начальный угол камеры (смотрим немного сверху и сбоку)
				_view()->SetProj(V3d_XposYposZpos);
				
				_view()->MustBeResized();
				_view()->RedrawImmediate();
			}
			catch (Standard_Failure& e)
			{
				System::Console::WriteLine("OCCT Error: {0}", gcnew System::String(e.GetMessageString()));
				return false;
			}
			return true;
		}

		//При изменении размера окна WPF сначала меняет размер самого 
		//HWND(через WinAPI SetWindowPos), затем вызывается _view()->MustBeResized() — 
		//OCCT пересчитывает вьюпорт и матрицу проекции.Без MustBeResized() картинка 
		//растянется или обрежется.
		// Метод изменения размера: использует WinAPI SetWindowPos
		void Resize(int width, int height)
		{
			if (!_view().IsNull() && !_view()->Window().IsNull())
			{
				// 1. Правильный DownCast: Aspect_Window -> WNT_Window
				Handle(WNT_Window) wntWindow = Handle(WNT_Window)::DownCast(_view()->Window());

				if (!wntWindow.IsNull())
				{
					// 2. Правильный каст: Aspect_Drawable (void*) -> HWND
					HWND hwnd = reinterpret_cast<HWND>(wntWindow->NativeHandle());

					if (hwnd != NULL)
					{
						SetWindowPos(hwnd, NULL, 0, 0, width, height, SWP_NOZORDER | SWP_NOACTIVATE);

						_view()->MustBeResized();
						_view()->Redraw();
					}
				}
			}
		}

		void ClearScene()
		{
			RemoveAllSnake();
			ClearCrystals();
			ClearMines();
			ClearSuperCrystals();
			RemoveShield();
			RemoveBoost();
			SetShipShield(false, 0.0);
			SetShipBoost(false, 0.0);
			RemoveBotHalos();

			for (auto& h : *_crystalHalos)
				if (!h.IsNull() && !_aisContext().IsNull())
					_aisContext()->Erase(h, Standard_False);
			_crystalHalos->clear();

			for (NCollection_DataMap<int, Handle(AIS_Shape)>::Iterator it(*_shipParts);
				it.More(); it.Next())
				if (!it.Value().IsNull())
					_aisContext()->Erase(it.Value(), Standard_False);
			_shipParts->Clear();
			_enginePart() = nullptr;

			// Стены и сетка — часть сцены: стираем адресно и чистим векторы.
			// EraseAll НЕ используем: он стёр бы и декорации, которые
			// в игровом цикле никто заново не рисует.
			for (auto& g : *_grid)
				if (!g.IsNull() && !_aisContext().IsNull())
					_aisContext()->Erase(g, Standard_False);
			_grid->clear();

			for (auto& w : *_walls)
				if (!w.IsNull() && !_aisContext().IsNull())
					_aisContext()->Erase(w, Standard_False);
			_walls->clear();

			//Оружие
			ClearProjectiles();
			RemoveWeapon();
			SetCrosshair(false, 0.0, 0.0, 0.0, 0.0);

			//Лабиринт
			CloseLabyrinth();
			_labState->clear();

			if (!_aisContext().IsNull())
				_aisContext()->UpdateCurrentViewer();
			_frameDirty++;
		}

		// ═══════════════════════════════════════════════════════════════
		// БЛОК 6. ЗМЕЙКА: сегменты, голова, движение
		// ═══════════════════════════════════════════════════════════════
		void AddSegment(double x, double y, double z, double radius, int index)
		{
			//Фолбэки обязательны : aisShape не должен остаться пустым(Handle без объекта)
			//— иначе _aisContext()->Display(aisShape) упадёт.

			//Паттерн для фолбэков и моделей один и тот же : строится геометрия → 
			//оборачивается в AIS_Shape → SetMode(1) (заливка) → цвет → пуш 
			//в вектор →  в контексте.

			static const Quantity_Color headColor(0.42, 0.44, 0.48, Quantity_TOC_RGB);
			static const Quantity_Color fallbackHeadColor(Quantity_NOC_RED);
			static const Quantity_Color tailColor(_tailR, _tailG, _tailB, Quantity_TOC_RGB);

			gp_Pnt center(x, y, z);

			// Резерв пустых слотов до index: боты живут на индексах 10000+,
			// между игроком и ботами вектор наращивается нулевыми Handle.
			// Нулевой Handle почти бесплатен, а индексы при этом никогда не сдвигаются.
			if (index >= static_cast<int>(_snakeSegments->size()))
			{
				int need = index + 1 - static_cast<int>(_snakeSegments->size());
				for (int k = 0; k < need; ++k)
				{
					_snakeSegments->push_back(Handle(AIS_Shape)());
					_basePositions->push_back(gp_Pnt(0, 0, 0));
					_positions->push_back(gp_Pnt(0, 0, 0));
					_segmentDirs->push_back(gp_Vec(0, 1, 0));
					_segApplied->push_back(gp_Pnt(1e18, 1e18, 1e18));   // для резерва/роста
					_segVisible->push_back(false);
					_segManualHide->push_back(false);					
				}
			}

			Handle(AIS_Shape) aisShape;
			gp_Pnt basePos = center;   // база по умолчанию — точка построения

			if (index == 0)
			{
				if (!_shipParts->IsEmpty())
				{
					// Корабль заменяет голову: визуал рисует PlaceShip,
					// здесь только заглушка для выравнивания индексов.
					_snakeSegments->push_back(Handle(AIS_Shape)());
					_basePositions->push_back(center);
					_positions->push_back(center);
					_segmentDirs->push_back(gp_Vec(0, 1, 0));
					_segApplied->push_back(gp_Pnt(1e18, 1e18, 1e18));   // для резерва/роста					   
					return;
				}
				if (_headModel != nullptr)
				{
					// Голова — загруженная .step-модель
					aisShape = new AIS_Shape(*_headModel);
					aisShape->SetColor(headColor);
					basePos = gp_Pnt(0, 0, 0);   // модель центрирована в нуле — вращение вокруг него
				}
				else
				{
					// Fallback — старая капсула
					gp_Ax2 ax2(gp_Pnt(center.X(), center.Y() - radius, center.Z()), gp_Dir(0, 1, 0));
					TopoDS_Shape cylinder = BRepPrimAPI_MakeCylinder(ax2, radius, radius * 2).Shape();
					TopoDS_Shape sphere1 = BRepPrimAPI_MakeSphere(gp_Pnt(center.X(), center.Y() + radius, center.Z()), radius).Shape();
					TopoDS_Shape sphere2 = BRepPrimAPI_MakeSphere(gp_Pnt(center.X(), center.Y() - radius, center.Z()), radius).Shape();

					BRepAlgoAPI_Fuse fuse1(cylinder, sphere1);
					fuse1.Build();
					if (!fuse1.IsDone())
					{
						BRepPrimAPI_MakeSphere fallback(center, radius);
						aisShape = new AIS_Shape(fallback.Shape());
						aisShape->SetColor(Quantity_Color(fallbackHeadColor));
					}
					else
					{
						BRepAlgoAPI_Fuse fuse2(fuse1.Shape(), sphere2);
						fuse2.Build();
						aisShape = new AIS_Shape(fuse2.IsDone() ? fuse2.Shape() : fuse1.Shape());
						aisShape->SetColor(Quantity_Color(0.75, 0.75, 0.75, Quantity_TOC_RGB));
					}
				}
			}
			else
			{
				TopoDS_Shape* tailModel = GetModel(1);
				if (tailModel != nullptr)
				{
					// Хвост рисуется нативным размером STEP-модели. Если модель
					// крупнее боевого радиуса сегмента, её сфера физически входит
					// в объём корпуса и «съедает» его куски с любого ракурса.
					// Лечим: один раз строим масштабированную копию под radius.

					// Насколько крупнее боевого радиуса рисуем хвост:
					// 1.0 = впритык (как было), 1.5 = в полтора раза крупнее
					static const double kTailSizeBoost = 1.5;

					static double tailScale = 0.0;      // посчитать один раз за сессию
					if (tailScale <= 0.0)
					{
						Bnd_Box box;
						BRepBndLib::Add(*tailModel, box);
						Standard_Real xmin, ymin, zmin, xmax, ymax, zmax;
						box.Get(xmin, ymin, zmin, xmax, ymax, zmax);
						double r = 0.5 * std::sqrt(
							(xmax - xmin) * (xmax - xmin) +
							(ymax - ymin) * (ymax - ymin) +
							(zmax - zmin) * (zmax - zmin));
						tailScale = (r > 1e-9) ? (radius * kTailSizeBoost / r) : 1.0;
						System::Diagnostics::Trace::WriteLine(System::String::Format(
							"[Tail] радиус модели хвоста={0:F2} → боевой радиус={1:F2}, масштаб={2:F3}",
							r, radius, tailScale));
					}

					// Масштабированная копия — тоже один раз, дальше без затрат.
					// Если у игрока и ботов РАЗНЫЕ радиусы сегментов — замени
					// static на std::map<double, TopoDS_Shape> с ключом radius.
					static TopoDS_Shape scaledTail;
					if (scaledTail.IsNull())
					{
						gp_Trsf scaleTrsf;
						scaleTrsf.SetScale(gp_Pnt(0, 0, 0), tailScale);
						scaledTail = BRepBuilderAPI_Transform(*tailModel, scaleTrsf, Standard_True).Shape();
					}

					aisShape = new AIS_Shape(scaledTail);
					aisShape->SetColor(tailColor);
					aisShape->SetTransparency(0.0);
					basePos = gp_Pnt(0, 0, 0);

					// как у кристалла: сразу ставим в нужную точку
					gp_Trsf trans;
					trans.SetTranslation(gp_Vec(gp_Pnt(0, 0, 0), center));
					aisShape->SetLocalTransformation(trans);
				}
				else
				{
					// Фолбэк — синяя сфера (обязателен: aisShape не должен остаться пустым)
					BRepPrimAPI_MakeSphere sphere(center, radius);
					aisShape = new AIS_Shape(sphere.Shape());
					aisShape->SetColor(tailColor);
					aisShape->SetTransparency(0.0);
				}
			}

			aisShape->SetDisplayMode(1);
			
			if (index < static_cast<int>(_snakeSegments->size()) && (*_snakeSegments)[index].IsNull())
			{
				// Переиспользование пустого слота: сегмент удалили (смерть бота),
				// а бот возродился или игрок вырос — пишем ровно в свой индекс
				(*_snakeSegments)[index] = aisShape;
				(*_basePositions)[index] = basePos;
				(*_positions)[index] = center;
				(*_segmentDirs)[index] = gp_Vec(0, 1, 0);
				(*_segApplied)[index] = gp_Pnt(1e18, 1e18, 1e18);
				(*_segVisible)[index] = true;
				(*_segManualHide)[index] = false;
			}
			else if (index == static_cast<int>(_snakeSegments->size()))
			{
				// Обычный рост вектора — поведение игрока, как и было
				_snakeSegments->push_back(aisShape);
				_basePositions->push_back(basePos);
				_positions->push_back(center);
				_segmentDirs->push_back(gp_Vec(0, 1, 0));
				_segApplied->push_back(gp_Pnt(1e18, 1e18, 1e18));
				_segVisible->push_back(true);
				_segManualHide->push_back(false);
			}
			else
			{
				// Слот занят живым сегментом — перезаписываем со стиранием старого
				if (!_aisContext().IsNull() && !(*_snakeSegments)[index].IsNull())
					_aisContext()->Erase((*_snakeSegments)[index], Standard_False);
				(*_snakeSegments)[index] = aisShape;
				(*_basePositions)[index] = basePos;
				(*_positions)[index] = center;
				(*_segmentDirs)[index] = gp_Vec(0, 1, 0);
				(*_segApplied)[index] = gp_Pnt(1e18, 1e18, 1e18);
				_frameDirty++;
				(*_segVisible)[index] = true;
				(*_segManualHide)[index] = false;
			}

			_frameDirty++;
			_aisContext()->Display(aisShape, Standard_False);
		}
		
		void HideSegment(int index)
		{
			if (index < 0 || _snakeSegments == nullptr) return;
			if ((size_t)index >= _snakeSegments->size()) return;
			if ((*_snakeSegments)[index].IsNull()) return;
			if (!_aisContext().IsNull())
				_aisContext()->Erase((*_snakeSegments)[index], Standard_False);
			PinSegmentHidden(index);
			if ((size_t)index < _segVisible->size()) (*_segVisible)[index] = false;
			if ((size_t)index < _segManualHide->size()) (*_segManualHide)[index] = true;
			_frameDirty++;
		}

		void MoveSegment(int index, double x, double y, double z)
		{
			if (index < 0 || index >= static_cast<int>(_snakeSegments->size())) return;
			gp_Pnt newPos(x, y, z);

			// Позиция обновляется ВСЕГДА — соседний сегмент читает её для направления
			if (index < static_cast<int>(_positions->size()))
				(*_positions)[index] = newPos;

			if ((*_snakeSegments)[index].IsNull()) return;

			// ── Ручное скрытие (HideSegment / CockpitHide): не показывать никогда ──
			if (index < static_cast<int>(_segManualHide->size()) && (*_segManualHide)[index])
				return;

			// Defensive resize (после RemoveAllSnake + повторного AddSegment)
			if (index >= static_cast<int>(_segVisible->size()))
				_segVisible->resize(index + 1, false);
			if (index >= static_cast<int>(_segManualHide->size()))
				_segManualHide->resize(index + 1, false);

			// ── Culling: реальный Erase вне конуса. Пропуск SetLocalTransformation
			//    НЕ убирает шейп из draw call — OCCT рисует его на старой позе,
			//    тратя тот же draw call. Erase — единственный способ убрать.
			//    Радиус 2.5 — габарит сегмента с запасом, чтобы не мигал на краю.
			static const double kSegRadius = 2.5;
			bool inView = InView(newPos.X(), newPos.Y(), newPos.Z(), 1e9, kSegRadius);

			if (!inView)
			{
				if ((*_segVisible)[index])
				{
					if (!_aisContext().IsNull())
						_aisContext()->Erase((*_snakeSegments)[index], Standard_False);
					(*_segVisible)[index] = false;
					// Sentinel: при возврате в конус guard провалится и применит
					// свежую позу, а не «всплывёт» на старой
					(*_segApplied)[index] = gp_Pnt(1e18, 1e18, 1e18);
					_cullErased++;
					_frameDirty++;
				}
				return;   // вне конуса — трансформацию не считаем
			}

			// Вернулся в конус — Display обратно
			if (!(*_segVisible)[index])
			{
				if (!_aisContext().IsNull())
					_aisContext()->Display((*_snakeSegments)[index], Standard_False);
				(*_segVisible)[index] = true;
				(*_segApplied)[index] = gp_Pnt(1e18, 1e18, 1e18);   // гарантированный апдейт позы
				_cullShown++;
				_frameDirty++;
			}

			// ── Guard: позиция не менялась — трансформацию не трогаем ──
			// spin из guard УБРАН: общий _segAppliedSpin на все сегменты — баг
			// (сегмент, вернувшийся с той же позицией, но с чужим spin, застывал).
			const gp_Pnt& applied = (*_segApplied)[index];
			if (abs(newPos.X() - applied.X()) < 1e-9 &&
				abs(newPos.Y() - applied.Y()) < 1e-9 &&
				abs(newPos.Z() - applied.Z()) < 1e-9)
				return;

			// ── Направление сегмента (на предыдущий) ──
			if (index > 0 && index - 1 < static_cast<int>(_positions->size()))
			{
				gp_Vec toPrev((*_positions)[index - 1], newPos);
				if (toPrev.Magnitude() > 1e-6)
				{
					toPrev.Normalize();
					(*_segmentDirs)[index] = toPrev;
				}
			}

			gp_Trsf trsf;
			gp_Vec dir = (*_segmentDirs)[index];

			if (index == 0 || !GetModel(1))
			{
				trsf.SetTranslation(gp_Vec((*_basePositions)[index], newPos));
			}
			else
			{
				gp_Dir fwd(dir);
				gp_Dir upRef(0, 0, 1);
				if (std::abs(fwd.Z()) > 0.999) upRef = gp_Dir(0, 1, 0);

				gp_Dir right = fwd.Crossed(upRef);
				gp_Dir up = gp_Dir(right.Crossed(fwd));

				double ang = _spinAngle * ((index % 2 == 0) ? 1.0 : -1.0);
				double c = cos(ang), s = sin(ang);
				gp_Dir r2(right.X() * c - up.X() * s, right.Y() * c - up.Y() * s, right.Z() * c - up.Z() * s);
				gp_Dir u2(up.X() * c + right.X() * s, up.Y() * c + right.Y() * s, up.Z() * c + right.Z() * s);

				trsf.SetValues(
					r2.X(), fwd.X(), u2.X(), newPos.X() - (*_basePositions)[index].X(),
					r2.Y(), fwd.Y(), u2.Y(), newPos.Y() - (*_basePositions)[index].Y(),
					r2.Z(), fwd.Z(), u2.Z(), newPos.Z() - (*_basePositions)[index].Z());
			}

			(*_snakeSegments)[index]->SetLocalTransformation(trsf);
			(*_segApplied)[index] = newPos;
			_segAppliedSpin = _spinAngle;   // это поле теперь косметика для совместимости — можно удалить
			_dbgTrsfSeg++;
			_frameDirty++;
		}

		void MoveHead(int headIndex, double x, double y, double z)
		{
			if (headIndex < 0 || (size_t)headIndex >= _snakeSegments->size()) return;
			if ((*_snakeSegments)[headIndex].IsNull()) return;

			gp_Pnt newPos(x, y, z);
			if (std::abs(newPos.X() - _headAppliedX) < 1e-9 &&
				std::abs(newPos.Y() - _headAppliedY) < 1e-9 &&
				std::abs(newPos.Z() - _headAppliedZ) < 1e-9 &&
				std::abs(_dirX - _headAppliedDirX) < 1e-9 &&
				std::abs(_dirY - _headAppliedDirY) < 1e-9 &&
				std::abs(_dirZ - _headAppliedDirZ) < 1e-9)
			{
				(*_positions)[headIndex] = newPos;   // соседям (сегменту 1) нужна свежая позиция
				return;
			}

			gp_Dir fwd(_dirX, _dirY, _dirZ);
			gp_Dir up(_upX, _upY, _upZ);

			gp_Dir right(fwd.Crossed(up));
			up = gp_Dir(right.Crossed(fwd));

			gp_Trsf trsf;
			// столбцы матрицы: локальный X -> right, Y -> fwd, Z -> up
			trsf.SetValues(
				right.X(), fwd.X(), up.X(), newPos.X() - (*_basePositions)[headIndex].X(),
				right.Y(), fwd.Y(), up.Y(), newPos.Y() - (*_basePositions)[headIndex].Y(),
				right.Z(), fwd.Z(), up.Z(), newPos.Z() - (*_basePositions)[headIndex].Z());


			if (_shipShieldOn && !_shipShield().IsNull())
			{
				gp_Trsf spin;
				spin.SetRotation(gp_Ax1(gp_Pnt(0, 0, 0), gp_Dir(0, 0, 1)), _spinAngle);
				_shipShield()->SetLocalTransformation(trsf.Multiplied(spin));
			}

			if (_shipBoostOn && !_shipBoost().IsNull())
			{
				gp_Trsf spin;
				spin.SetRotation(gp_Ax1(gp_Pnt(0, 0, 0), gp_Dir(0, 0, 1)), _spinAngle);
				_shipBoost()->SetLocalTransformation(trsf.Multiplied(spin));
			}

			(*_snakeSegments)[headIndex]->SetLocalTransformation(trsf);	
			_headAppliedX = newPos.X(); _headAppliedY = newPos.Y(); _headAppliedZ = newPos.Z();
			_headAppliedDirX = _dirX; _headAppliedDirY = _dirY; _headAppliedDirZ = _dirZ;
			_dbgTrsfSeg++; _frameDirty++;
		}

		// Сегмент «удаляется» обнулением слота: элемент из вектора НЕ стирается,
		// иначе сдвинулись бы индексы всех сегментов после него.
		// Вызывается при смерти бота; при респауне AddSegment переиспользует слот.
		void RemoveSegment(int index)
		{
			if (index < 0 || index >= static_cast<int>(_snakeSegments->size())) return;
			if ((*_snakeSegments)[index].IsNull()) return;
			if (!_aisContext().IsNull())
				_aisContext()->Erase((*_snakeSegments)[index], Standard_False);
			(*_snakeSegments)[index] = Handle(AIS_Shape)();
			if ((size_t)index < _segVisible->size()) (*_segVisible)[index] = false;
			// _segManualHide не сбрасываем: AddSegment выставит false при переиспользовании
			_frameDirty++;
		}

		void RemoveAllSnake()
		{
			// Скрытие из кабины переживать рестарт нельзя: флаги по индексам
			// повиснут на новых сегментах после respawn — вернём всё скрытое
			RestoreCockpitHidden();
			_cockpitPinnedCount = 0;

			int erased = 0;
			for (auto& seg : *_snakeSegments)
			{
				if (seg.IsNull()) continue;   // заглушка корабля — стирать нечего
				if (!_aisContext().IsNull()) { _aisContext()->Erase(seg, Standard_False); ++erased; }
			}
			
			_snakeSegments->clear();
			_basePositions->clear();
			_positions->clear();
			_segmentDirs->clear();
			_segApplied->clear();
			_segVisible->clear();
			_segManualHide->clear();
			if (!_aisContext().IsNull())
				_aisContext()->UpdateCurrentViewer();
			_frameDirty++;			

			System::Diagnostics::Trace::WriteLine(
				System::String::Format("[Reset] сегментов стёрто: {0}", erased));
		}

		// ═══════════════════════════════════════════════════════════════
		// БЛОК 7. ДЕКОРАЦИИ АРЕНЫ: стены, сетка, звёзды
		// ═══════════════════════════════════════════════════════════════
		//Для стен - вспомогательный
		void AddWallBox(const gp_Pnt& p, double dx, double dy, double dz)
		{
			TopoDS_Shape w = BRepPrimAPI_MakeBox(p, dx, dy, dz).Shape();
			Handle(AIS_Shape) aisShape = new AIS_Shape(w);
			aisShape->SetDisplayMode(1);
			aisShape->SetColor(Quantity_Color(0.18, 0.18, 0.22, Quantity_TOC_RGB));
			aisShape->SetTransparency(0.9);

			// Скрыть граничные линии рёбер: по умолчанию AIS рисует контуры
			// граней серыми линиями — на светлом фоне они пробиваются.
			//aisShape->Attributes()->SetFaceBoundaryDraw(Standard_False);

			// вместо SetFaceBoundaryDraw(false):
			Handle(Prs3d_LineAspect) boundary = new Prs3d_LineAspect(
				Quantity_Color(0.18, 0.18, 0.22, Quantity_TOC_RGB), // цвет = цвет стены
				Aspect_TOL_SOLID,
				1.0);                                               // толщина 1 px
			aisShape->Attributes()->SetFaceBoundaryAspect(boundary);

			_walls->push_back(aisShape);
			_frameDirty++;
			_aisContext()->Display(aisShape, Standard_False);
		}

		void CreateWalls(double arenaSize)
		{
			_halfExtent = arenaSize / 2.0;
			double half = arenaSize / 2.0;
			double thickness = 1.0;

			// Левая и правая (X)
			AddWallBox(gp_Pnt(-half - thickness / 2.0, -half, -half), thickness, arenaSize, arenaSize);
			AddWallBox(gp_Pnt(half - thickness / 2.0, -half, -half), thickness, arenaSize, arenaSize);

			// Передняя и задняя (Y)
			AddWallBox(gp_Pnt(-half, -half - thickness / 2.0, -half), arenaSize, thickness, arenaSize);
			AddWallBox(gp_Pnt(-half, half - thickness / 2.0, -half), arenaSize, thickness, arenaSize);

			// Пол и потолок (Z)
			AddWallBox(gp_Pnt(-half, -half, -half - thickness / 2.0), arenaSize, arenaSize, thickness);
			AddWallBox(gp_Pnt(-half, -half, half - thickness / 2.0), arenaSize, arenaSize, thickness);
		}

		// Процедурное звёздное небо: N случайных точек на сфере радиуса radius
		// вокруг центра арены. Звёзды — настоящая 3D-геометрия, поэтому небо
		// «поворачивается» вместе с камерой без какого-либо кода фона.
		//
		// Ключевой приём: звёзды НЕ создаются как 400 отдельных AIS_Shape —
		// они группируются по яркости и склеиваются в 3 компаунда
		// (TopoDS_Compound). Один Display на группу вместо одного на звезду.
		//void CreateStarSky() { CreateStarSky(800, 240.0); }
		void CreateStarSky(int count, double radius)
		{
			std::mt19937 rng(42); // фиксированное зерно: небо одинаково при каждом запуске
			std::normal_distribution<double>      gauss(0.0, 1.0);
			std::uniform_real_distribution<double> uni(0.0, 1.0);

			// Три группы яркости: тусклые (60%), средние (30%), яркие (10%)
			std::vector<TopoDS_Shape> groups[3];

			for (int k = 0; k < count; ++k)
			{
				// Равномерное направление на сфере: три гауссовых координаты,
				// нормировка. Тривиальный подход «угол = random*2π» даёт
				// сгущение к полюсам — здесь этого нет.
				double x = gauss(rng), y = gauss(rng), z = gauss(rng);
				double len = std::sqrt(x * x + y * y + z * z);
				if (len < 1e-9) continue;
				x /= len; y /= len; z /= len;

				// Лёгкий разброс радиуса (±10%) — глубина, не влияет на картинку
				double r = radius * (0.9 + 0.2 * uni(rng));
				gp_Pnt p(x * r, y * r, z * r);

				// Размер звезды: 0.2..1.2 — на расстоянии 120 это 1–6 пикселей
				double s = 0.2 + 1.0 * uni(rng);
				TopoDS_Shape star = BRepPrimAPI_MakeBox(
					gp_Pnt(p.X() - s / 2, p.Y() - s / 2, p.Z() - s / 2),
					gp_Pnt(p.X() + s / 2, p.Y() + s / 2, p.Z() + s / 2)).Shape();

				double b = uni(rng);
				groups[b < 0.6 ? 0 : (b < 0.9 ? 1 : 2)].push_back(star);
			}

			static const double cols[3][3] = {
				{ 0.55, 0.55, 0.65 },  // тусклые — холодный серый
				{ 0.80, 0.80, 0.90 },  // средние
				{ 1.00, 1.00, 1.00 }   // яркие — чистый белый
			};

			for (int g = 0; g < 3; ++g)
			{
				if (groups[g].empty()) continue;

				BRep_Builder bb;
				TopoDS_Compound comp;
				bb.MakeCompound(comp);
				for (const auto& s : groups[g]) bb.Add(comp, s);

				Handle(AIS_Shape) ais = new AIS_Shape(comp);
				ais->SetDisplayMode(1);
				ais->SetColor(Quantity_Color(cols[g][0], cols[g][1], cols[g][2], Quantity_TOC_RGB));
				_frameDirty++;
				_aisContext()->Display(ais, Standard_False);
				_stars->push_back(ais);
			}
			_aisContext()->UpdateCurrentViewer();
		}

		void AddArenaLine(const gp_Pnt& p1, const gp_Pnt& p2)
		{
			BRepBuilderAPI_MakeEdge edge(p1, p2);
			Handle(AIS_Shape) aisEdge = new AIS_Shape(edge.Shape());
			aisEdge->SetDisplayMode(0);
			aisEdge->SetColor(Quantity_Color(Quantity_NOC_BLACK));
			_frameDirty++;
			_aisContext()->Display(aisEdge, Standard_False);
			_grid->push_back(aisEdge);
		}

		void AddGridLine(const gp_Pnt& p1, const gp_Pnt& p2, Quantity_NameOfColor baseColor)
		{
			BRepBuilderAPI_MakeEdge edge(p1, p2);
			Handle(AIS_Shape) aisEdge = new AIS_Shape(edge.Shape());

			// Режим 0 = только каркас (линии), это важно для сетки
			aisEdge->SetDisplayMode(0);

			// Создаем серый цвет вручную (R=105, G=105, B=105 примерно как DIMGRAY)
			aisEdge->SetColor(Quantity_Color(Quantity_NOC_BLUEVIOLET));

			_frameDirty++;
			_aisContext()->Display(aisEdge, Standard_False);
		}

		// Статический helper вместо лямбды: в managed-классах C++/CLI лямбды
		// запрещены (компилятор превращает их в локальный класс — это не разрешено
		// в member-функции managed-класса). AddGridEdge добавляет одно ребро в
		// compound-грань.
		static void AddGridEdge(TopoDS_Compound& face, BRep_Builder& bb,
			const gp_Pnt& p1, const gp_Pnt& p2)
		{
			BRepBuilderAPI_MakeEdge edge(p1, p2);
			if (edge.IsDone()) bb.Add(face, edge.Edge());
		}

		void CreateGrid(double arenaSize, double step)
		{
			if (_aisContext().IsNull() || _view().IsNull()) return;

			_halfExtent = arenaSize / 2.0;
			double half = arenaSize / 2.0;

			// ── 6 compound'ов вместо 588 одиночных AIS_Shape ──
			// Раньше каждая линия — отдельный AIS_Shape (588 draw calls).
			// Теперь 6 compound'ов (по одному на грань куба) — 6 draw calls.
			// Grid не куллится (всегда в сцене) и составляет 82% displayed
			// после куллинга кристаллов. Слияние даёт крупнейший выигрыш FPS.
			//
			// Индексы граней:
			// 0: X = -half  (левая)
			// 1: X = +half  (правая)
			// 2: Y = -half  (передняя)
			// 3: Y = +half  (задняя)
			// 4: Z = -half  (нижняя)
			// 5: Z = +half  (верхняя)
			TopoDS_Compound faces[6];
			BRep_Builder bb;
			for (int i = 0; i < 6; ++i) bb.MakeCompound(faces[i]);

			for (double s = -half; s <= half + 0.01; s += step)
			{
				// Z = ±half (пол и потолок)
				AddGridEdge(faces[4], bb, gp_Pnt(s, -half, -half), gp_Pnt(s, half, -half));
				AddGridEdge(faces[4], bb, gp_Pnt(-half, s, -half), gp_Pnt(half, s, -half));
				AddGridEdge(faces[5], bb, gp_Pnt(s, -half, half), gp_Pnt(s, half, half));
				AddGridEdge(faces[5], bb, gp_Pnt(-half, s, half), gp_Pnt(half, s, half));

				// X = ±half (левая и правая грани)
				AddGridEdge(faces[0], bb, gp_Pnt(-half, s, -half), gp_Pnt(-half, s, half));
				AddGridEdge(faces[0], bb, gp_Pnt(-half, -half, s), gp_Pnt(-half, half, s));
				AddGridEdge(faces[1], bb, gp_Pnt(half, s, -half), gp_Pnt(half, s, half));
				AddGridEdge(faces[1], bb, gp_Pnt(half, -half, s), gp_Pnt(half, half, s));

				// Y = ±half (передняя и задняя)
				AddGridEdge(faces[2], bb, gp_Pnt(s, -half, -half), gp_Pnt(s, -half, half));
				AddGridEdge(faces[2], bb, gp_Pnt(-half, -half, s), gp_Pnt(half, -half, s));
				AddGridEdge(faces[3], bb, gp_Pnt(s, half, -half), gp_Pnt(s, half, half));
				AddGridEdge(faces[3], bb, gp_Pnt(-half, half, s), gp_Pnt(half, half, s));
			}

			// 6 AIS_Shape, по одному на грань. SetDisplayMode(0) — wireframe,
			// как у одиночных линий. Цвет — тот же BLUEVIOLET.
			for (int i = 0; i < 6; ++i)
			{
				Handle(AIS_Shape) ais = new AIS_Shape(faces[i]);
				ais->SetDisplayMode(0);
				ais->SetColor(Quantity_Color(Quantity_NOC_BLUEVIOLET));
				_frameDirty++;
				_aisContext()->Display(ais, Standard_False);
				_grid->push_back(ais);
			}
			_aisContext()->UpdateCurrentViewer();
		}

		// Показать/спрятать стены (клавиша T). Сам TopoDS_Shape стен
		// не разрушается — только их видимость в контексте.
		void SetWallsVisible(bool visible)
		{
			if (_aisContext().IsNull()) return;
			for (auto& w : *_walls)
			{
				if (w.IsNull()) continue;
				if (visible) _aisContext()->Display(w, Standard_False);
				else         _aisContext()->Erase(w, Standard_False);
				_frameDirty++;
			}

			// Сетка повторяет судьбу стен: один флаг — обе декорации.    
			for (auto& g : *_grid)
			{
				if (g.IsNull()) continue;
				if (visible) _aisContext()->Display(g, Standard_False);
				else         _aisContext()->Erase(g, Standard_False);
			}
			_frameDirty++;
			_aisContext()->UpdateCurrentViewer();
		}

		// ═══════════════════════════════════════════════════════════════
		// БЛОК 8. ПОДСВЕТКА ГРАНИЦЫ (режим «без стен», клавиша T)
		// ═══════════════════════════════════════════════════════════════
		// Запоминает геометрию арены для подсветки границы.
		// Шаг обязан совпадать с тем, что передан в CreateGrid —
		// иначе ячейки подсветки разъедутся с линиями сетки.
		void SetHighlightGrid(double arenaSize, double cellSize)
		{
			// Арена изменилась (переход между миссиями): старые ячейки не только
			// висят на экране, но и удерживают геометрию под старые координаты.
			// Ключи ячеек у арен разных размеров пересекаются — кэш с лживой
			// геометрией надо именно вычистить, Erase недостаточно.
			if (!_highlights->empty() &&
				(std::abs(_arenaHalf - arenaSize / 2.0) > 1e-6 ||
					std::abs(_cellSize - cellSize) > 1e-6))
			{
				ClearBoundaryHighlights();
				_highlightLevels->clear();
			}

			_arenaHalf = arenaSize / 2.0;
			_cellSize = cellSize;
		}



		// Гасит всю подсветку разом (рестарт, выход из режима)
		void ClearBoundaryHighlights()
		{
			if (_aisContext().IsNull()) return;
			for (auto& kv : *_highlights)
				if (!kv.second.IsNull())
					_aisContext()->Erase(kv.second, Standard_False);
			_highlights->clear();
			_frameDirty++;
			_aisContext()->UpdateCurrentViewer();
		}

		// Ключ ячейки: плоскость (axis*2+side) в старших битах,
		// индексы i, j — в младших. Уникален для каждой ячейки каждой грани.
		static long long CellKey(int axis, int side, int i, int j)
		{
			long long plane = (long long)axis * 2 + (side > 0 ? 1 : 0);
			return (plane << 32) | ((long long)(i & 0xFFFF) << 16) | (long long)(j & 0xFFFF);
		}

		// Включить/выключить подсветку одной ячейки границы
		void SetHighlightCell(int axis, int side, int i, int j, bool on)
		{
			if (_aisContext().IsNull()) return;
			long long key = CellKey(axis, side, i, j);
			auto it = _highlights->find(key);

			if (on)
			{
				if (it != _highlights->end())
				{
					// грань уже в кэше — просто вернуть на сцену
					if (!it->second.IsNull())
						_aisContext()->Display(it->second, Standard_False);
					_frameDirty++;
					return;
				}

				Handle(AIS_Shape) ais = MakeCellFace(axis, side, i, j);
				_aisContext()->Display(ais, Standard_False);
				(*_highlights)[key] = ais;
				_aisContext()->UpdateCurrentViewer();
			}
			else
			{
				if (it == _highlights->end()) return;
				if (!it->second.IsNull())
					_aisContext()->Erase(it->second, Standard_False);
				_highlights->erase(it);
				_frameDirty++;
				_aisContext()->UpdateCurrentViewer();
			}
		}

		// Уровень яркости ячейки: 0 — погасить, 1 — максимально плотная.
		// Прозрачность = обратная яркость: уровень 1 → 0.20 (плотное пятно),
		// уровень 0.3 → ~0.65 (еле заметная тень).
		// Запись в кэше при level <= 0 НЕ удаляется: грань понадобится
		// снова, когда пятно вернётся — пересоздавать BRep недёшево.
		void SetHighlightLevel(int axis, int side, int i, int j, double level)
		{
			if (_aisContext().IsNull()) return;
			if (level < 0.0) level = 0.0;
			if (level > 1.0) level = 1.0;

			long long key = CellKey(axis, side, i, j);
			auto it = _highlights->find(key);

			if (level <= 0.0)
			{
				if (it != _highlights->end() && !it->second.IsNull())
					_aisContext()->Erase(it->second, Standard_False);
				_frameDirty++;
				return;
			}

			if (it == _highlights->end())
			{
				(*_highlights)[key] = MakeCellFace(axis, side, i, j);
				it = _highlights->find(key);
			}

			Handle(AIS_Shape) ais = it->second;
			if (ais.IsNull()) return;

			// Guard: уровень не изменился — Display не зовём. Подсветка живёт
			// на каждом тике по каждой ячейке: без guard это сотни ложных
			// обновлений презентации в секунду.
			auto lvl = _highlightLevels->find(key);
			if (lvl != _highlightLevels->end() &&
				std::abs(level - lvl->second) < 0.01)
				return;
			(*_highlightLevels)[key] = level;

			ais->SetTransparency(0.85 - 0.65 * level);
			// Display после Erase: погашенная ячейка из кэша снова на сцене
			_frameDirty++;
			_aisContext()->Display(ais, Standard_False);
			//UpdateCurrentViewer здесь НЕТ — его вызывает CommitHighlights
		}

		// Одна перерисовка на весь пакет изменений уровня
		void CommitHighlights()
		{
			if (!_aisContext().IsNull())
				_aisContext()->UpdateCurrentViewer();
		}

		// Строит квадрат-грань одной ячейки на заданной плоскости границы
		Handle(AIS_Shape) MakeCellFace(int axis, int side, int i, int j)
		{
			// Сдвиг +0.02 наружу: ячейка не должна лежать точно на линии сетки
			// (координаты совпадают до бита) — иначе z-fighting, грань то видна,
			// то проваливается под линии при вращении камеры.
			double h = _arenaHalf + 0.02;
			double u1 = -_arenaHalf + i * _cellSize;
			double u2 = u1 + _cellSize;
			double v1 = -_arenaHalf + j * _cellSize;
			double v2 = v1 + _cellSize;

			gp_Pnt p[4];
			switch (axis)
			{
			case 0: // плоскость X = ±h; u — вдоль Y, v — вдоль Z
				p[0] = gp_Pnt(side * h, u1, v1);
				p[1] = gp_Pnt(side * h, u2, v1);
				p[2] = gp_Pnt(side * h, u2, v2);
				p[3] = gp_Pnt(side * h, u1, v2);
				break;
			case 1: // плоскость Y = ±h; u — вдоль X, v — вдоль Z
				p[0] = gp_Pnt(u1, side * h, v1);
				p[1] = gp_Pnt(u2, side * h, v1);
				p[2] = gp_Pnt(u2, side * h, v2);
				p[3] = gp_Pnt(u1, side * h, v2);
				break;
			default: // axis == 2: плоскость Z = ±h; u — вдоль X, v — вдоль Y
				p[0] = gp_Pnt(u1, v1, side * h);
				p[1] = gp_Pnt(u2, v1, side * h);
				p[2] = gp_Pnt(u2, v2, side * h);
				p[3] = gp_Pnt(u1, v2, side * h);
				break;
			}

			// Замкнутый полигон из 4 точек → провод (Wire) → плоская грань (Face).
			// Mode 1 (заливка) работает только с гранями — набор рёбер не подойдёт.
			BRepBuilderAPI_MakePolygon poly(p[0], p[1], p[2], p[3], Standard_True);
			TopoDS_Shape face = BRepBuilderAPI_MakeFace(poly.Wire(), Standard_True).Shape();

			Handle(AIS_Shape) ais = new AIS_Shape(face);
			ais->SetDisplayMode(1);
			ais->SetColor(Quantity_Color(0.13, 0.55, 0.30, Quantity_TOC_RGB)); // изумрудный — тёмнее оранжевого раза в три // оранжевый
			ais->SetTransparency(0.2);                                         // сцена просвечивает
			return ais;
		}

		// ═══════════════════════════════════════════════════════════════
		// БЛОК 9. КРИСТАЛЛЫ
		// ═══════════════════════════════════════════════════════════════
		void ClearCrystals()
		{
			for (auto& c : *_crystals)
				if (!c.IsNull() && !_aisContext().IsNull())
					_aisContext()->Erase(c, Standard_False);			
			//ореол
			for (auto& h : *_crystalHalos)
				if (!h.IsNull() && !_aisContext().IsNull())
					_aisContext()->Erase(h, Standard_False);
			_frameDirty++;
			_crystalHalos->clear();
			_crystals->clear();
			_crystalsVisible->clear();
			_crystalHalosVisible->clear();
		}

		void AddCrystalAt(int index, double x, double y, double z, double radius)
		{
			gp_Pnt center(x, y, z);
			Handle(AIS_Shape) aisShape;
			TopoDS_Shape* model = GetModel(2);

			if (model != nullptr)
			{
				aisShape = new AIS_Shape(*model);
				aisShape->SetColor(Quantity_Color(0.40, 0.65, 1.00, Quantity_TOC_RGB)); // светло-синий
				aisShape->SetTransparency(0.0);
			}
			else
			{
				BRepPrimAPI_MakeSphere sphere(center, radius);
				aisShape = new AIS_Shape(sphere.Shape());
				aisShape->SetColor(Quantity_Color(Quantity_NOC_CYAN));
			}
			aisShape->SetDisplayMode(1);

			if (index >= (int)_crystals->size())    _crystals->resize(index + 1);
			if (index >= (int)_crystalBase->size()) _crystalBase->resize(index + 1, gp_Pnt(0, 0, 0));
			(*_crystals)[index] = aisShape;
			(*_crystalBase)[index] = center;
			if (index >= (int)_crystalsVisible->size()) _crystalsVisible->resize(index + 1, false);
			(*_crystalsVisible)[index] = true;

			// Малый ореол вокруг кристалла: обозначает «съедобность».
			// Два круга, радиус чуть меньше высоты кристалла.
			// позицию и ориентацию каждый кадр задаёт UpdateCrystalOrientations.

			const double haloR = radius * 1.25;
			TopoDS_Compound halo;
			BRep_Builder hb;
			hb.MakeCompound(halo);

			// Оси наклонены на 45° от вертикали: при вращении вокруг up меняется
			// азимут кругов — вертикальный круг вращение «не видит» (симметрия).
			const double s45 = 0.7;
			static const double hAxes[2][3] = 
			{
				{ 0.0, s45, s45 },      // наклон в плоскости YZ
				{ s45, 0.0, s45 }       // наклон в плоскости XZ
			};
			//static const double hAxes[2][3] = { {0, 0, 1}, {0, 1, 0} };
			for (int k = 0; k < 2; ++k)
			{
				gp_Ax2 ax(gp_Pnt(0, 0, 0), gp_Dir(hAxes[k][0], hAxes[k][1], hAxes[k][2]));
				hb.Add(halo, BRepBuilderAPI_MakeEdge(gp_Circ(ax, haloR)).Edge());
			}
			Handle(AIS_Shape) haloShape = new AIS_Shape(halo);
			haloShape->SetDisplayMode(0);
			haloShape->SetColor(Quantity_Color(1.00, 0.72, 0.20, Quantity_TOC_RGB)); // янтарный
			if (index >= (int)_crystalHalos->size()) _crystalHalos->resize(index + 1);
			(*_crystalHalos)[index] = haloShape;
			if (index >= (int)_crystalHalosVisible->size()) _crystalHalosVisible->resize(index + 1, false);
			(*_crystalHalosVisible)[index] = true;
			
			// Стартовая позиция обоих объектов — до первого кадра не висят в нуле
			gp_Trsf trans;
			trans.SetTranslation(gp_Vec(gp_Pnt(0, 0, 0), center));
			if (model != nullptr) aisShape->SetLocalTransformation(trans);
			haloShape->SetLocalTransformation(trans);

			// Оба дисплея отложенные; перерисовка — один раз на весь спавн
			_frameDirty++;
			_aisContext()->Display(haloShape, Standard_False);
			_aisContext()->Display(aisShape, Standard_False);			
		}

		void RemoveCrystalAt(int index)
		{
			if (index < 0 || index >= static_cast<int>(_crystals->size())) return;
			if (!(*_crystals)[index].IsNull() && !_aisContext().IsNull())
				_aisContext()->Erase((*_crystals)[index], Standard_False);
			_crystals->erase(_crystals->begin() + index);
			if (index < (int)_crystalBase->size())
				_crystalBase->erase(_crystalBase->begin() + index);

			//ореол
			if (index < (int)_crystalHalos->size() && !(*_crystalHalos)[index].IsNull() && !_aisContext().IsNull())
				_aisContext()->Erase((*_crystalHalos)[index], Standard_False);
			if (index < (int)_crystalHalos->size())
				_crystalHalos->erase(_crystalHalos->begin() + index);
			if (index < (int)_crystalsVisible->size())
				_crystalsVisible->erase(_crystalsVisible->begin() + index);
			if (index < (int)_crystalHalosVisible->size())
				_crystalHalosVisible->erase(_crystalHalosVisible->begin() + index);
			_frameDirty++;
		}

		// Ориентирует все кристаллы 
		void UpdateCrystalOrientations()
		{
			static const double kCrystalRadius = 1.5;   // кристалл + ореол
			static const double kSuperRadius = 3.0;     // супер-кристалл с оболочкой
			static const double kShellRadius = 4.0;     // щиты и бусты — сферы вокруг корабля

			if (_aisContext().IsNull()) return;
			if (_crystals->empty() && _superCrystals->empty() &&
				_shields->empty() && _boosts->empty() && _weapons->empty()) return;

			static double s_lastSpin = -1e9;
			if (std::abs(_spinAngle - s_lastSpin) < 1e-9) return;
			s_lastSpin = _spinAngle;

			gp_Dir fwd(_dirX, _dirY, _dirZ);
			gp_Dir up(_upX, _upY, _upZ);

			gp_Dir right(fwd.Crossed(up));
			up = gp_Dir(right.Crossed(fwd));			

			// вращение вокруг вертикали (up): поворачиваем right и fwd, ось up 
			// не трогаем
			//Это формула Родригеса в упрощённом виде для угла вокруг фиксированной оси.
			//Один общий _spinAngle экономит состояние : не нужно хранить фазу
			//каждого кристалла.UpdateSpin(dt) инкрементирует угол и заворачивает 
			//его в 2π — чтобы double не рос бесконечно и не терял точность.
			double c = cos(_spinAngle), s = sin(_spinAngle);
			gp_Dir rightR(right.X() * c - fwd.X() * s,
				right.Y() * c - fwd.Y() * s,
				right.Z() * c - fwd.Z() * s);
			gp_Dir fwdR(fwd.X() * c + right.X() * s,
				fwd.Y() * c + right.Y() * s,
				fwd.Z() * c + right.Z() * s);			
			
			// Порционное вращение: каждый кадр обновляем только 1/4 кристаллов.
			// Угол общий — проснувшийся подхватит текущий, отставание максимум кадр.
			// Супер-кристаллы, щиты, бусты и пикапы не дробим — их единицы.
			const int chunkCount = 4;
			++_spinFrame;
			int spinChunk = _spinFrame % chunkCount;

			// Диагностика порционного вращения: сколько кристаллов обновлено за секунду.
			// Статические локальные — обходим запрет нативных полей в managed-классе.
			static int spinDebugCount = 0;
			static std::chrono::steady_clock::time_point spinDebugLast = std::chrono::steady_clock::now();

			auto spinNow = std::chrono::steady_clock::now();
			double spinDt = std::chrono::duration<double>(spinNow - spinDebugLast).count();

			for (size_t i = 0; i < _crystals->size(); ++i)
			{
				if ((*_crystals)[i].IsNull()) continue;

				gp_Pnt pos = (*_crystalBase)[i];

				// ── Culling с гистерезисом: 45 — показать, 60 — скрыть ──
				// Между 45 и 60 не меняем состояние — не мигает на краю.
				// InView(pos, radius, margin): margin — «запас» конуса в юнитах.
				bool isVisible = i < _crystalsVisible->size() && (*_crystalsVisible)[i];
				bool inNear = InView(pos.X(), pos.Y(), pos.Z(), 45.0, kCrystalRadius);
				bool inFar = !InView(pos.X(), pos.Y(), pos.Z(), 60.0, kCrystalRadius);

				if (isVisible && inFar)
				{
					if (!_aisContext().IsNull())
					{
						_aisContext()->Erase((*_crystals)[i], Standard_False);
						if (i < _crystalHalos->size() && !(*_crystalHalos)[i].IsNull())
							_aisContext()->Erase((*_crystalHalos)[i], Standard_False);
					}
					(*_crystalsVisible)[i] = false;
					if (i < _crystalHalosVisible->size()) (*_crystalHalosVisible)[i] = false;
					_frameDirty++;
					continue;   // скрытый — трансформацию не считаем
				}

				if (!isVisible && inNear)
				{
					if (!_aisContext().IsNull())
					{
						_aisContext()->Display((*_crystals)[i], Standard_False);
						if (i < _crystalHalos->size() && !(*_crystalHalos)[i].IsNull())
							_aisContext()->Display((*_crystalHalos)[i], Standard_False);
					}
					(*_crystalsVisible)[i] = true;
					if (i < _crystalHalosVisible->size()) (*_crystalHalosVisible)[i] = true;
					_frameDirty++;
					// Не continue — сейчас применим трансформацию с актуальной позой
				}

				if (!(*_crystalsVisible)[i]) continue;   // всё ещё скрыт — не двигаем

				if ((int)(i % chunkCount) != spinChunk) continue;
				if (!InView(pos.X(), pos.Y(), pos.Z(), 50.0, kCrystalRadius)) continue;

				//Метод SetValues принимает матрицу по строкам.
				//Первые три столбца — базис локальной системы координат
				//(куда смотрят локальные X, Y, Z объекта), 
				//четвёртый — вектор переноса.Это стандартная компоновка : 
				//строим ортонормированный базис(right, forward, up) и кладём его
				//в матрицу.
				gp_Trsf trsf;
				trsf.SetValues(
					rightR.X(), fwdR.X(), up.X(), pos.X(),
					rightR.Y(), fwdR.Y(), up.Y(), pos.Y(),
					rightR.Z(), fwdR.Z(), up.Z(), pos.Z());

				(*_crystals)[i]->SetLocalTransformation(trsf);
				_dbgTrsfCrystal++; _frameDirty++;
				// Ореол: та же матрица, что у кристалла — вращается синхронно
				if (i < _crystalHalos->size() && !(*_crystalHalos)[i].IsNull())
					(*_crystalHalos)[i]->SetLocalTransformation(trsf);
				++spinDebugCount;
			}

			for (size_t i = 0; i < _superCrystals->size(); ++i)
			{
				if ((*_superCrystals)[i].IsNull()) continue;

				gp_Pnt pos = (*_superBase)[i];

				if (!InView(pos.X(), pos.Y(), pos.Z(), 50.0, kSuperRadius)) continue;

				gp_Trsf trsf;
				trsf.SetValues(
					rightR.X(), fwdR.X(), up.X(), pos.X(),
					rightR.Y(), fwdR.Y(), up.Y(), pos.Y(),
					rightR.Z(), fwdR.Z(), up.Z(), pos.Z());

				(*_superCrystals)[i]->SetLocalTransformation(trsf);
				_dbgTrsfOther++; _frameDirty++;
			}

			// Оболочки супер-кристаллов: та же матрица, что у кристалла —
			// клетка вращается синхронно с ним, сфера внутри вращения не заметна
			// (и не должна: она симметрична), но круги дают эффект живого вращения.
			for (size_t i = 0; i < _superSpheres->size(); ++i)
			{
				if ((*_superSpheres)[i].IsNull()) continue;

				gp_Pnt pos = (*_superBase)[i];
				if (!InView(pos.X(), pos.Y(), pos.Z(), 50.0, kShellRadius)) continue;

				gp_Trsf trsf;
				trsf.SetValues(
					rightR.X(), fwdR.X(), up.X(), pos.X(),
					rightR.Y(), fwdR.Y(), up.Y(), pos.Y(),
					rightR.Z(), fwdR.Z(), up.Z(), pos.Z());

				(*_superSpheres)[i]->SetLocalTransformation(trsf);
				_dbgTrsfOther++; _frameDirty++;
			}

			// Щит: та же матрица, что и у кристаллов — ориентируется вместе с кораблём
			for (size_t i = 0; i < _shields->size(); ++i)
			{
				if ((*_shields)[i].IsNull()) continue;
				gp_Pnt pos = (*_shieldBase)[i];
				if (!InView(pos.X(), pos.Y(), pos.Z(), 50.0, kShellRadius)) continue;

				gp_Trsf trsf;
				trsf.SetValues(
					rightR.X(), fwdR.X(), up.X(), pos.X(),
					rightR.Y(), fwdR.Y(), up.Y(), pos.Y(),
					rightR.Z(), fwdR.Z(), up.Z(), pos.Z());
				(*_shields)[i]->SetLocalTransformation(trsf);

				if (i < _shieldShells->size() && !(*_shieldShells)[i].IsNull())
					(*_shieldShells)[i]->SetLocalTransformation(trsf);
				_dbgTrsfOther++; _frameDirty++;
			}

			//Ускорение
			for (size_t i = 0; i < _boosts->size(); ++i)
			{
				if ((*_boosts)[i].IsNull()) continue;
				gp_Pnt pos = (*_boostBase)[i];
				if (!InView(pos.X(), pos.Y(), pos.Z(), 50.0, kShellRadius)) continue;

				gp_Trsf trsf;
				trsf.SetValues(
					rightR.X(), fwdR.X(), up.X(), pos.X(),
					rightR.Y(), fwdR.Y(), up.Y(), pos.Y(),
					rightR.Z(), fwdR.Z(), up.Z(), pos.Z());
				(*_boosts)[i]->SetLocalTransformation(trsf);

				if (i < _boostShells->size() && !(*_boostShells)[i].IsNull())
					(*_boostShells)[i]->SetLocalTransformation(trsf);
				_dbgTrsfOther++; _frameDirty++;
			}

			// Пикап оружия: та же матрица, что у кристаллов
			for (size_t i = 0; i < _weapons->size(); ++i)
			{
				if ((*_weapons)[i].IsNull()) continue;
				gp_Pnt pos = (*_weaponBase)[i];
				if (!InView(pos.X(), pos.Y(), pos.Z(), 50.0, kShellRadius)) continue;

				gp_Trsf trsf;
				trsf.SetValues(
					rightR.X(), fwdR.X(), up.X(), pos.X(),
					rightR.Y(), fwdR.Y(), up.Y(), pos.Y(),
					rightR.Z(), fwdR.Z(), up.Z(), pos.Z());
				(*_weapons)[i]->SetLocalTransformation(trsf);

				if (i < _weaponShells->size() && !(*_weaponShells)[i].IsNull())
					(*_weaponShells)[i]->SetLocalTransformation(trsf);
				_dbgTrsfOther++; _frameDirty++;
			}

			// ── Culling мин : статичны, только Erase / Display по конусу ──
			// Мины не двигаются в UpdateCrystalOrientations — позиция в _mineBase.
			// Радиус 1.5 — габарит мины с запасом.
			static const double kMineRadius = 1.5;
			for (size_t i = 0; i < _mines->size(); ++i)
			{
				if ((*_mines)[i].IsNull()) continue;

				gp_Pnt pos = (*_mineBase)[i];
				bool isVisible = i < _minesVisible->size() && (*_minesVisible)[i];
				bool inNear = InView(pos.X(), pos.Y(), pos.Z(), 45.0, kMineRadius);
				bool inFar = !InView(pos.X(), pos.Y(), pos.Z(), 60.0, kMineRadius);

				if (isVisible && inFar)
				{
					if (!_aisContext().IsNull())
						_aisContext()->Erase((*_mines)[i], Standard_False);
					(*_minesVisible)[i] = false;
					_frameDirty++;
				}
				else if (!isVisible && inNear)
				{
					if (!_aisContext().IsNull())
						_aisContext()->Display((*_mines)[i], Standard_False);
					(*_minesVisible)[i] = true;
					_frameDirty++;
				}
			}
		}

		void UpdateSpin(double dt)
		{
			_spinAngle += dt * SpinSpeed;
			// держим угол в пределах 2π, чтобы double не рос бесконечно
			if (_spinAngle > 2.0 * M_PI) _spinAngle -= 2.0 * M_PI;
		}

		// ═══════════════════════════════════════════════════════════════
		// БЛОК 10. СУПЕР-КРИСТАЛЛЫ
		// ═══════════════════════════════════════════════════════════════
		void AddSuperCrystalAt(double x, double y, double z, double radius)
		{
			gp_Pnt center(x, y, z);
			Handle(AIS_Shape) aisShape;
			TopoDS_Shape* model = GetModel(8);

			if (model != nullptr)
			{
				aisShape = new AIS_Shape(*model);
				aisShape->SetColor(Quantity_Color(0.55, 0.15, 0.95, Quantity_TOC_RGB)); // глубокий фиолетовый
				aisShape->SetTransparency(0.0);
			}
			else
			{
				// Модель не загрузилась — fallback: крупная сфера того же цвета
				BRepPrimAPI_MakeSphere big(center, radius * 2.0);
				aisShape = new AIS_Shape(big.Shape());
				aisShape->SetColor(Quantity_Color(0.55, 0.15, 0.95, Quantity_TOC_RGB));
			}
			aisShape->SetDisplayMode(1);

			// Супер-кристаллы добавляются строго в конец: RemoveSuperCrystalAt
			// делает erase по индексу, и списки должны оставаться плотными
			_superCrystals->push_back(aisShape);
			_superBase->push_back(center);

			if (model != nullptr)
			{
				gp_Trsf trans;
				trans.SetTranslation(gp_Vec(gp_Pnt(0, 0, 0), center));
				aisShape->SetLocalTransformation(trans);
			}

			// Standard_False: спавн заменяет сразу три кристалла,
			// перерисовку делает общий Redraw() игрового кадра
			_frameDirty++;
			_aisContext()->Display(aisShape, Standard_False);

			// Оболочка: полупрозрачная сфера + «клетка» из трёх больших кругов.
			// Вращать идеально гладкую сферу бессмысленно — геометрия симметрична,
			// вращение видно только когда есть структура: круги и дают эту структуру.
			// Всё строится в нуле: позицию подставит трансформация из UpdateCrystalOrientations.
			const double shellR = radius * 4.0;
			const double cageR = shellR * 0.9;   // клетка чуть меньше сферы

			const double s45 = 0.7;
			static const double axes[3][3] = {
				{ 0.0,  s45, s45 },
				{ s45,  0.0, s45 },
				{ 0.0, -s45, s45 }
			};

			TopoDS_Compound shell;
			BRep_Builder bb;
			bb.MakeCompound(shell);
			bb.Add(shell, BRepPrimAPI_MakeSphere(shellR).Shape());   // сфера ОДНА

			for (int k = 0; k < 3; ++k)
			{
				gp_Ax2 ax(gp_Pnt(0, 0, 0), gp_Dir(axes[k][0], axes[k][1], axes[k][2]));
				bb.Add(shell, BRepBuilderAPI_MakeEdge(gp_Circ(ax, cageR)).Edge());
			}

			Handle(AIS_Shape) sphereShape = new AIS_Shape(shell);
			sphereShape->SetDisplayMode(1);
			sphereShape->SetColor(Quantity_Color(0.55, 0.15, 0.95, Quantity_TOC_RGB));
			sphereShape->SetTransparency(0.70);   // прозрачнее прежних 0.55
			
			// Стартовая позиция: до первого кадра вращения оболочка не должна
			// висеть в начале координат арены
			gp_Trsf init;
			init.SetTranslation(gp_Vec(gp_Pnt(0, 0, 0), center));
			sphereShape->SetLocalTransformation(init);

			_superSpheres->push_back(sphereShape);
			_frameDirty++;
			_aisContext()->Display(sphereShape, Standard_False);
		}

		void RemoveSuperCrystalAt(int index)
		{
			if (index < 0 || index >= static_cast<int>(_superCrystals->size())) return;
			if (!_aisContext().IsNull())
			{
				if (!(*_superCrystals)[index].IsNull())
					_aisContext()->Erase((*_superCrystals)[index], Standard_False);
				if (index < (int)_superSpheres->size() && !(*_superSpheres)[index].IsNull())
					_aisContext()->Erase((*_superSpheres)[index], Standard_False);
			}
			_superCrystals->erase(_superCrystals->begin() + index);
			if (index < (int)_superSpheres->size())
				_superSpheres->erase(_superSpheres->begin() + index);
			if (index < (int)_superBase->size())
				_superBase->erase(_superBase->begin() + index);
			_frameDirty++;
		}

		void ClearSuperCrystals()
		{
			for (auto& s : *_superCrystals)
				if (!s.IsNull() && !_aisContext().IsNull())
					_aisContext()->Erase(s, Standard_False);
			for (auto& sp : *_superSpheres)
				if (!sp.IsNull() && !_aisContext().IsNull())
					_aisContext()->Erase(sp, Standard_False);
			_superCrystals->clear();
			_superSpheres->clear();
			_superBase->clear();
			_frameDirty++;
		}

		// ═══════════════════════════════════════════════════════════════
		// БЛОК 11. ЩИТЫ: щит на арене + ореол защиты корабля
		// ═══════════════════════════════════════════════════════════════
		//Щит
		void AddShieldAt(double x, double y, double z, double size)
		{
			gp_Pnt center(x, y, z);
			Handle(AIS_Shape) aisShape;
			TopoDS_Shape* model = GetModel(9);

			if (model != nullptr)
			{
				aisShape = new AIS_Shape(*model);
				aisShape->SetColor(Quantity_Color(0.10, 0.85, 0.70, Quantity_TOC_RGB)); // бирюзовый
				aisShape->SetTransparency(0.30);
			}
			else
			{
				// Модель щита ещё не нарисована/не загрузилась — fallback-сфера
				BRepPrimAPI_MakeSphere big(center, size * 0.6);
				aisShape = new AIS_Shape(big.Shape());
				aisShape->SetColor(Quantity_Color(0.10, 0.85, 0.70, Quantity_TOC_RGB));
			}
			aisShape->SetDisplayMode(1);

			_shields->push_back(aisShape);
			_shieldBase->push_back(center);

			if (model != nullptr)
			{
				gp_Trsf trans;
				trans.SetTranslation(gp_Vec(gp_Pnt(0, 0, 0), center));
				aisShape->SetLocalTransformation(trans);
			}

			// Оболочка щита: кокон — сфера + клетка из трёх наклонных кругов,
			// бирюза как у ореола корабля. Ось (0,0,1) наклонена на 45°,
			// иначе вращение вокруг up на ней не видно.
			const double shellR = size * 1.5;
			const double cageR = shellR * 0.9;

			const double s45 = 0.7;
			static const double axes[3][3] = {
				{ 0.0,  s45, s45 },
				{ s45,  0.0, s45 },
				{ 0.0, -s45, s45 }
			};

			TopoDS_Compound shell;
			BRep_Builder bb;
			bb.MakeCompound(shell);
			bb.Add(shell, BRepPrimAPI_MakeSphere(shellR).Shape());

			for (int k = 0; k < 3; ++k)
			{
				gp_Ax2 ax(gp_Pnt(0, 0, 0), gp_Dir(axes[k][0], axes[k][1], axes[k][2]));
				bb.Add(shell, BRepBuilderAPI_MakeEdge(gp_Circ(ax, cageR)).Edge());
			}

			Handle(AIS_Shape) shellShape = new AIS_Shape(shell);
			shellShape->SetDisplayMode(1);
			shellShape->SetColor(Quantity_Color(0.10, 0.85, 0.70, Quantity_TOC_RGB)); // бирюза
			shellShape->SetTransparency(0.70);

			gp_Trsf init;
			init.SetTranslation(gp_Vec(gp_Pnt(0, 0, 0), center));
			shellShape->SetLocalTransformation(init);
			_aisContext()->Display(shellShape, Standard_False);
			_shieldShells->push_back(shellShape);
			_aisContext()->Display(aisShape, Standard_False);
			_frameDirty++;
		}

		// Ореол защиты вокруг корабля: кокон — полупрозрачная сфера и клетка
		// из трёх наклонных на 45° кругов. Вращение вокруг локальной вертикали
		// задаёт PlaceShip (кадр × спин), поэтому клетка проворачивается синхронно
		// с кристаллами на арене.
		void SetShipShield(bool on, double radius)
		{
			if (on == _shipShieldOn) return;
			_shipShieldOn = on;

			if (!_shipShield().IsNull() && !_aisContext().IsNull())
				_aisContext()->Erase(_shipShield(), Standard_False);
			_shipShield() = nullptr;

			if (!on) { _frameDirty++; return; };

			const double s45 = 0.7;
			static const double axes[3][3] = {
				{ 0.0,  s45, s45 },
				{ s45,  0.0, s45 },
				{ 0.0, -s45, s45 }
			};

			TopoDS_Compound shell;
			BRep_Builder bb;
			bb.MakeCompound(shell);

			// Сфера-кокон: та же модель «оболочки», что у супер-кристалла,
			// но плотнее — прозрачность 0.55 даёт ощущение энергетического поля
			bb.Add(shell, BRepPrimAPI_MakeSphere(radius).Shape());

			for (int k = 0; k < 3; ++k)
			{
				gp_Ax2 ax(gp_Pnt(0, 0, 0), gp_Dir(axes[k][0], axes[k][1], axes[k][2]));
				bb.Add(shell, BRepBuilderAPI_MakeEdge(gp_Circ(ax, radius * 0.98)).Edge());
			}

			Handle(AIS_Shape) s = new AIS_Shape(shell);
			s->SetDisplayMode(1);
			s->SetColor(Quantity_Color(0.10, 0.85, 0.70, Quantity_TOC_RGB)); // бирюза
			s->SetTransparency(0.75);   // было бы 0.85 — еле видно; 0.55 = «кокон»
			_shipShield() = s;
			_aisContext()->Display(s, Standard_False);
			_frameDirty++;
		}

		// Ореол защиты бота: кокон как у игрока. on=true — создание,
		// on=false — стирание. Позицию ведёт PlaceBotShip
		void SetBotShipShield(int botId, bool on, double radius)
		{
			if (botId < 0) return;
			// Defensive: если botId выше размера — растянуть. Правка на будущее,
			// если kMaxBotSlots=32 окажется мало.
			if (botId >= (int)_botShieldHalo->size())
				_botShieldHalo->resize(botId + 1, Handle(AIS_Shape)());

			Handle(AIS_Shape)& halo = (*_botShieldHalo)[botId];
			if (!on && halo.IsNull()) return;

			if (!halo.IsNull() && !_aisContext().IsNull())
				_aisContext()->Erase(halo, Standard_False);
			halo = NULL;

			if (!on) { _frameDirty++; return; };

			static const double axes[3][3] = {
				{ 0.0,  0.7, 0.7 },
				{ 0.7,  0.0, 0.7 },
				{ 0.0, -0.7, 0.7 }
			};

			TopoDS_Compound shell;
			BRep_Builder bb;
			bb.MakeCompound(shell);
			bb.Add(shell, BRepPrimAPI_MakeSphere(radius).Shape());
			for (int k = 0; k < 3; ++k)
			{
				gp_Ax2 ax(gp_Pnt(0, 0, 0), gp_Dir(axes[k][0], axes[k][1], axes[k][2]));
				bb.Add(shell, BRepBuilderAPI_MakeEdge(gp_Circ(ax, radius * 0.98)).Edge());
			}

			Handle(AIS_Shape) s = new AIS_Shape(shell);
			s->SetDisplayMode(1);
			s->SetColor(Quantity_Color(0.10, 0.85, 0.70, Quantity_TOC_RGB)); // бирюза
			s->SetTransparency(0.75);
			halo = s;
			_aisContext()->Display(s, Standard_False);
			if (_haloLayer >= 0) halo->SetZLayer(_haloLayer);
			_frameDirty++;
		}

		// Щит снят с арены: пропало время или подобран игроком
		void RemoveShield()
		{
			if (!_aisContext().IsNull())
			{
				for (auto& s : *_shields)
					if (!s.IsNull()) _aisContext()->Erase(s, Standard_False);
				for (auto& s : *_shieldShells)
					if (!s.IsNull()) _aisContext()->Erase(s, Standard_False);
			}
			_shields->clear();
			_shieldBase->clear();
			_shieldShells->clear();
			_frameDirty++;
		}

		// ═══════════════════════════════════════════════════════════════
		// БЛОК 11.1 Ускорение: ускорение на арене + ореол ускорения корабля
		// ═══════════════════════════════════════════════════════════════
		void AddBoostAt(double x, double y, double z, double size)
		{
			gp_Pnt center(x, y, z);
			Handle(AIS_Shape) aisShape;
			TopoDS_Shape* model = GetModel(10);

			if (model != nullptr)
			{
				aisShape = new AIS_Shape(*model);
				aisShape->SetColor(Quantity_Color(0.80, 1.00, 0.15, Quantity_TOC_RGB));
				aisShape->SetTransparency(0.0);
			}
			else
			{
				BRepPrimAPI_MakeSphere big(center, size * 0.6);
				aisShape = new AIS_Shape(big.Shape());
				aisShape->SetColor(Quantity_Color(0.80, 1.00, 0.15, Quantity_TOC_RGB));
			}
			aisShape->SetDisplayMode(1);

			_boosts->push_back(aisShape);
			_boostBase->push_back(center);

			if (model != nullptr)
			{
				gp_Trsf trans;
				trans.SetTranslation(gp_Vec(gp_Pnt(0, 0, 0), center));
				aisShape->SetLocalTransformation(trans);
			}

			// Оболочка буста: сфера + клетка из трёх наклонных кругов — читается
			// как «заряженная» капсула, а не как обычный кристалл
			const double shellR = size * 1.5;
			const double cageR = shellR * 0.9;

			const double s45 = 0.7;
			static const double axes[3][3] = {
				{ 0.0,  s45, s45 },
				{ s45,  0.0, s45 },
				{ 0.0, -s45, s45 }
			};

			TopoDS_Compound shell;
			BRep_Builder bb;
			bb.MakeCompound(shell);
			bb.Add(shell, BRepPrimAPI_MakeSphere(shellR).Shape());

			for (int k = 0; k < 3; ++k)
			{
				gp_Ax2 ax(gp_Pnt(0, 0, 0), gp_Dir(axes[k][0], axes[k][1], axes[k][2]));
				bb.Add(shell, BRepBuilderAPI_MakeEdge(gp_Circ(ax, cageR)).Edge());
			}

			Handle(AIS_Shape) shellShape = new AIS_Shape(shell);
			shellShape->SetDisplayMode(1);
			shellShape->SetColor(Quantity_Color(0.80, 1.00, 0.15, Quantity_TOC_RGB));
			shellShape->SetTransparency(0.55);

			gp_Trsf init;
			init.SetTranslation(gp_Vec(gp_Pnt(0, 0, 0), center));
			shellShape->SetLocalTransformation(init);
			_boostShells->push_back(shellShape);

			_aisContext()->Display(shellShape, Standard_False);
			_aisContext()->Display(aisShape, Standard_False);
			_frameDirty++;
		}

		void SetShipBoost(bool on, double radius)
		{
			if (on == _shipBoostOn) return;
			_shipBoostOn = on;

			if (!_shipBoost().IsNull() && !_aisContext().IsNull())
				_aisContext()->Erase(_shipBoost(), Standard_False);
			_shipBoost() = nullptr;

			if (!on) { _frameDirty++; return; }

			const double s45 = 0.7;
			static const double axes[3][3] = {
				{ 0.0,  s45, s45 },
				{ s45,  0.0, s45 },
				{ 0.0, -s45, s45 }
			};

			TopoDS_Compound shell;
			BRep_Builder bb;
			bb.MakeCompound(shell);
			bb.Add(shell, BRepPrimAPI_MakeSphere(radius).Shape());

			for (int k = 0; k < 3; ++k)
			{
				gp_Ax2 ax(gp_Pnt(0, 0, 0), gp_Dir(axes[k][0], axes[k][1], axes[k][2]));
				bb.Add(shell, BRepBuilderAPI_MakeEdge(gp_Circ(ax, radius * 0.98)).Edge());
			}

			Handle(AIS_Shape) s = new AIS_Shape(shell);
			s->SetDisplayMode(1);
			s->SetColor(Quantity_Color(0.80, 1.00, 0.15, Quantity_TOC_RGB));
			s->SetTransparency(0.75);
			_shipBoost() = s;
			_aisContext()->Display(s, Standard_False);
			_frameDirty++;
		}

		// Ореол ускорения бота: сфера без клетки, оранжевый
		void SetBotShipBoost(int botId, bool on, double radius)
		{
			if (botId < 0) return;
			// Defensive: если botId выше размера — растянуть. Правка на будущее,
			// если kMaxBotSlots=32 окажется мало.
			if (botId >= (int)_botBoostHalo->size())
				_botBoostHalo->resize(botId + 1, Handle(AIS_Shape)());

			Handle(AIS_Shape)& halo = (*_botBoostHalo)[botId];
			if (!on && halo.IsNull()) return;

			if (!halo.IsNull() && !_aisContext().IsNull())
				_aisContext()->Erase(halo, Standard_False);
			halo = NULL;

			if (!on) { _frameDirty++; return; };

			Handle(AIS_Shape) s = new AIS_Shape(BRepPrimAPI_MakeSphere(radius).Shape());
			s->SetDisplayMode(1);
			s->SetColor(Quantity_Color(1.00, 0.55, 0.10, Quantity_TOC_RGB)); // оранжевый
			s->SetTransparency(0.80);
			halo = s;
			_aisContext()->Display(s, Standard_False);
			_frameDirty++;
		}

		void RemoveBoost()
		{
			if (!_aisContext().IsNull())
			{
				for (auto& b : *_boosts)
					if (!b.IsNull()) _aisContext()->Erase(b, Standard_False);
				for (auto& b : *_boostShells)
					if (!b.IsNull()) _aisContext()->Erase(b, Standard_False);
			}
			_boosts->clear();
			_boostBase->clear();
			_boostShells->clear();
			_frameDirty++;
		}

		// Гасим ореолы всех ботов разом: рестарт, выход в меню, разрушение прокси.
		// Идемпотентен — вызывай когда угодно
		void RemoveBotHalos()
		{
			if (!_aisContext().IsNull())
			{
				for (size_t i = 0; i < _botShieldHalo->size(); ++i)
					if (!(*_botShieldHalo)[i].IsNull())
						_aisContext()->Erase((*_botShieldHalo)[i], Standard_False);
				for (size_t i = 0; i < _botBoostHalo->size(); ++i)
					if (!(*_botBoostHalo)[i].IsNull())
						_aisContext()->Erase((*_botBoostHalo)[i], Standard_False);
			}

			// FIX BOT-SCALE: было resize(3) — захардкожено под Count=3.
			// После ClearScene при 15 ботах вектор сжимался до 3, и следующий
			// SetBotShipShield(botId=3..14) обращался к [3..14] на векторе
			// размера 3 → access violation (ExecutionEngineException).
			//
			// Теперь: вектор сохраняет размер kMaxBotSlots (32) — совпадает с
			// конструктором. Содержимое зануляем, размер не сжимаем.
			const size_t kMaxBotSlots = 32;
			_botShieldHalo->clear();
			_botShieldHalo->resize(kMaxBotSlots, Handle(AIS_Shape)());
			_botBoostHalo->clear();
			_botBoostHalo->resize(kMaxBotSlots, Handle(AIS_Shape)());

			_frameDirty++;
		}

		// ═══════════════════════════════════════════════════════════════
		// БЛОК 11.2 Пикап оружия: одна штука на арене
		// ═══════════════════════════════════════════════════════════════
		void AddWeaponAt(double x, double y, double z, double size)
		{
			gp_Pnt center(x, y, z);
			Handle(AIS_Shape) aisShape;
			TopoDS_Shape* model = GetModel(ModelWeapon);

			if (model != nullptr)
			{
				aisShape = new AIS_Shape(*model);
				aisShape->SetColor(Quantity_Color(1.00, 0.45, 0.10, Quantity_TOC_RGB)); // оружейный оранжевый
				aisShape->SetTransparency(0.0);
			}
			else
			{
				// Фолбэки обязательны: aisShape не должен остаться пустым (БЛОК 6)
				BRepPrimAPI_MakeSphere big(center, size * 0.6);
				aisShape = new AIS_Shape(big.Shape());
				aisShape->SetColor(Quantity_Color(1.00, 0.45, 0.10, Quantity_TOC_RGB));
			}
			aisShape->SetDisplayMode(1);

			_weapons->push_back(aisShape);
			_weaponBase->push_back(center);

			if (model != nullptr)
			{
				gp_Trsf trans;
				trans.SetTranslation(gp_Vec(gp_Pnt(0, 0, 0), center));
				aisShape->SetLocalTransformation(trans);
			}

			// Оболочка пикапа: та же схема «сфера + клетка», что у щита и буста —
			// игрок обязан отличать её от кристалла с любого ракурса
			const double shellR = size * 1.5;
			const double cageR = shellR * 0.9;
			const double s45 = 0.7;
			static const double axes[3][3] = {
				{ 0.0,  s45, s45 },
				{ s45,  0.0, s45 },
				{ 0.0, -s45, s45 }
			};

			TopoDS_Compound shell;
			BRep_Builder bb;
			bb.MakeCompound(shell);
			bb.Add(shell, BRepPrimAPI_MakeSphere(shellR).Shape());
			for (int k = 0; k < 3; ++k)
			{
				gp_Ax2 ax(gp_Pnt(0, 0, 0), gp_Dir(axes[k][0], axes[k][1], axes[k][2]));
				bb.Add(shell, BRepBuilderAPI_MakeEdge(gp_Circ(ax, cageR)).Edge());
			}

			Handle(AIS_Shape) shellShape = new AIS_Shape(shell);
			shellShape->SetDisplayMode(1);
			shellShape->SetColor(Quantity_Color(1.00, 0.45, 0.10, Quantity_TOC_RGB));
			shellShape->SetTransparency(0.55);

			gp_Trsf init;
			init.SetTranslation(gp_Vec(gp_Pnt(0, 0, 0), center));
			shellShape->SetLocalTransformation(init);
			_weaponShells->push_back(shellShape);

			// Стандартный_False: пикап один, но общая перерисовка кадра дешевле
			_aisContext()->Display(shellShape, Standard_False);
			_aisContext()->Display(aisShape, Standard_False);
			_frameDirty++;
		}

		// Пикап подобран или пропало время: убираем целиком
		void RemoveWeapon()
		{
			if (!_aisContext().IsNull())
			{
				for (auto& w : *_weapons)
					if (!w.IsNull()) _aisContext()->Erase(w, Standard_False);
				for (auto& w : *_weaponShells)
					if (!w.IsNull()) _aisContext()->Erase(w, Standard_False);
			}
			_weapons->clear();
			_weaponBase->clear();
			_weaponShells->clear();
			_frameDirty++;
		}

		// ═══════════════════════════════════════════════════════════════
		// БЛОК 12. МИНЫ
		// ═══════════════════════════════════════════════════════════════
		void RemoveMineAt(int index)
		{
			if (index < 0 || index >= static_cast<int>(_mines->size())) return;
			if (!(*_mines)[index].IsNull() && !_aisContext().IsNull())
			{
				_aisContext()->Erase((*_mines)[index], Standard_False);
				_mineFree->push_back((*_mines)[index]);   // шейп жив — в пул
			}
			_mines->erase(_mines->begin() + index);
			if (index < (int)_minesVisible->size())
				_minesVisible->erase(_minesVisible->begin() + index);
			if (index < (int)_mineBase->size())
				_mineBase->erase(_mineBase->begin() + index);
			_frameDirty++;
		}

		//Мины
		void ClearMines()
		{
			for (auto& m : *_mines)
				if (!m.IsNull() && !_aisContext().IsNull())
				{
					_aisContext()->Erase(m, Standard_False);
					_mineFree->push_back(m);   // тоже в пул
				}
			_mines->clear();
			_minesVisible->clear();
			_mineBase->clear();
			_frameDirty++;
		}

		void AddMineAt(int index, double x, double y, double z, double radius)
		{
			static const Quantity_Color mineColor(Quantity_NOC_ORANGE);
			static const Quantity_Color fallbackColor(Quantity_NOC_RED);

			gp_Pnt center(x, y, z);
			Handle(AIS_Shape) aisShape;
			
			if (!_mineFree->empty())
			{
				// Переиспользование: геометрия и презентация уже построены,
				// нужна только новая позиция и Display
				aisShape = _mineFree->back();
				_mineFree->pop_back();
			}

			if (aisShape.IsNull())
			{
				// Пул пуст — строим с нуля, как раньше
				TopoDS_Shape* model = GetModel(4);
				if (model != nullptr)
				{
					aisShape = new AIS_Shape(*model);
					aisShape->SetColor(mineColor);
					aisShape->SetDisplayMode(1);
				}
				else
				{
					BRepPrimAPI_MakeSphere sphere(center, radius);
					aisShape = new AIS_Shape(sphere.Shape());
					aisShape->SetColor(fallbackColor);
					aisShape->SetDisplayMode(1);
				}
			}

			if (index >= (int)_mines->size())    _mines->resize(index + 1);
			if (index >= (int)_mineBase->size()) _mineBase->resize(index + 1, gp_Pnt(0, 0, 0));
			if (index >= (int)_minesVisible->size())  _minesVisible->resize(index + 1, false);
			(*_mines)[index] = aisShape;
			(*_mineBase)[index] = center;
			(*_minesVisible)[index] = true;

			gp_Trsf trans;
			trans.SetTranslation(gp_Vec(gp_Pnt(0, 0, 0), center));
			aisShape->SetLocalTransformation(trans);

			_aisContext()->Display(aisShape, Standard_False);
			_frameDirty++;
		}

		// ═══════════════════════════════════════════════════════════════
		// БЛОК 12.1 СНАРЯДЫ: плазменный заряд
		// ═══════════════════════════════════════════════════════════════
		// Цвет по умолчанию для будущих снарядов (меняет кастомайзер)
		void SetProjectileColor(double r, double g, double b)
		{
			_projR = r; _projG = g; _projB = b;
		}

		// Перекрасить уже летящие (смена настроек на лету)
		void SetProjectileColorAt(int index, double r, double g, double b)
		{
			if (index < 0 || index >= (int)_projectiles->size()) return;
			if ((*_projectiles)[index].IsNull()) return;
			(*_projectiles)[index]->SetColor(Quantity_Color(r, g, b, Quantity_TOC_RGB));
		}

		// Платье снаряда — не модель, а процедурный «болт» из двух капсул:
		// яркое ядро (полёт) и бледный хвост (след). Обе строим вдоль
		// локальной Y — разворот по вектору полёта уже делает MoveProjectile
		// тем же базисом, что у хвоста: локальная Y смотрит по курсу.
		void AddProjectileAt(int index, double x, double y, double z,
			double dirX, double dirY, double dirZ,
			double size)
		{
			gp_Pnt center(x, y, z);
			Handle(AIS_Shape) aisShape;
			TopoDS_Shape* model = GetModel(ModelProjectile);

			if (model != nullptr)
			{
				// Модель снаряда: масштабируем под боевой размер, как хвост.
				// Без этого модель рисуется нативным размером —size и
				// ProjectileVisualScale на неё не влияют
				static const double kProjSizeBoost = 1.5;


				// Целевой радиус: считает C# (size), здесь только множитель поверх
				static double projScale = 0.0;      // посчитать один раз за сессию
				if (projScale <= 0.0)
				{
					Bnd_Box box;
					BRepBndLib::Add(*model, box);
					Standard_Real xmin, ymin, zmin, xmax, ymax, zmax;
					box.Get(xmin, ymin, zmin, xmax, ymax, zmax);
					double r = 0.5 * std::sqrt(
						(xmax - xmin) * (xmax - xmin) +
						(ymax - ymin) * (ymax - ymin) +
						(zmax - zmin) * (zmax - zmin));
					projScale = (r > 1e-9) ? (size * kProjSizeBoost / r) : 1.0;
					System::Diagnostics::Trace::WriteLine(System::String::Format(
						"[Proj] радиус модели снаряда={0:F2} → целевой радиус={1:F2}, масштаб={2:F3}",
						r, size * kProjSizeBoost, projScale));
				}

				static TopoDS_Shape scaledProj;
				if (scaledProj.IsNull())
				{
					gp_Trsf scaleTrsf;
					scaleTrsf.SetScale(gp_Pnt(0, 0, 0), projScale);
					scaledProj = BRepBuilderAPI_Transform(*model, scaleTrsf, Standard_True).Shape();
				}

				aisShape = new AIS_Shape(scaledProj);
				aisShape->SetColor(Quantity_Color(_projR, _projG, _projB, Quantity_TOC_RGB));
				aisShape->SetTransparency(0.0);
			}
			else
			{
				// Ядро: капсула = цилиндр + полусферы, длина ~4 размера, ось — локальная Y
				double coreLen = size * 4.0;
				double coreR = size;

				TopoDS_Compound bolt;
				BRep_Builder bb;
				bb.MakeCompound(bolt);

				gp_Ax2 coreAxis(gp_Pnt(0, -coreLen / 2.0, 0), gp_Dir(0, 1, 0));
				bb.Add(bolt, BRepPrimAPI_MakeCylinder(coreAxis, coreR, coreLen).Shape());
				bb.Add(bolt, BRepPrimAPI_MakeSphere(gp_Pnt(0, -coreLen / 2.0, 0), coreR).Shape());
				bb.Add(bolt, BRepPrimAPI_MakeSphere(gp_Pnt(0, coreLen / 2.0, 0), coreR).Shape());

				// Хвост: тоньше и длиннее, тянется назад (−Y), полупрозрачный.
				// Двух капсул хватает: на скорости глаз склеивает их в полосу.
				double tailLen = size * 9.0;
				double tailR = size * 0.45;

				gp_Ax2 tailAxis(gp_Pnt(0, -coreLen / 2.0 - tailLen, 0), gp_Dir(0, 1, 0));
				bb.Add(bolt, BRepPrimAPI_MakeCylinder(tailAxis, tailR, tailLen).Shape());
				bb.Add(bolt, BRepPrimAPI_MakeSphere(gp_Pnt(0, -coreLen / 2.0 - tailLen, 0), tailR).Shape());

				aisShape = new AIS_Shape(bolt);
				aisShape->SetColor(Quantity_Color(_projR, _projG, _projB, Quantity_TOC_RGB));
				// Один цвет на весь компаунд, «два слоя» создаёт прозрачность:
				// хвост просвечивает сквозь ядро — дёшево и читается
				aisShape->SetTransparency(0.25);
			}
			aisShape->SetDisplayMode(1);

			if (index >= (int)_projectiles->size())    _projectiles->resize(index + 1);
			if (index >= (int)_projectilePos->size())  _projectilePos->resize(index + 1, gp_Pnt(0, 0, 0));
			if (index >= (int)_projectileDirs->size()) _projectileDirs->resize(index + 1, gp_Vec(0, 1, 0));
			if (index >= (int)_projApplied->size())    _projApplied->resize(index + 1, gp_Pnt(1e18, 1e18, 1e18));
			//(*_projApplied)[index] = center;
			(*_projectiles)[index] = aisShape;
			(*_projectilePos)[index] = center;
			(*_projectileDirs)[index] = gp_Vec(dirX, dirY, dirZ);

			if (model != nullptr)
			{
				// Модель: не вертим, только перенос в точку спавна.
				// Без переноса shape живёт в origin — в центре корабля (кастомайзер).
				gp_Trsf trans;
				trans.SetTranslation(gp_Vec(gp_Pnt(0, 0, 0), center));
				aisShape->SetLocalTransformation(trans);
			}
			else
			{
				// Фолбэк: болт строится вокруг нуля — перенос + разворот по курсу,
				// тот же базис right/fwd/up, что в MoveProjectile
				gp_Vec dir = (*_projectileDirs)[index];
				double len = dir.Magnitude();
				gp_Trsf trsf;

				if (len > 1e-6)
				{
					gp_Dir fwd(dir);
					gp_Dir upRef(0, 0, 1);
					if (std::abs(fwd.Z()) > 0.999) upRef = gp_Dir(0, 1, 0);

					gp_Dir right = fwd.Crossed(upRef);
					gp_Dir up = gp_Dir(right.Crossed(fwd));

					trsf.SetValues(
						right.X(), fwd.X(), up.X(), center.X(),
						right.Y(), fwd.Y(), up.Y(), center.Y(),
						right.Z(), fwd.Z(), up.Z(), center.Z());
				}
				else
					trsf.SetTranslation(gp_Vec(gp_Pnt(0, 0, 0), center));

				aisShape->SetLocalTransformation(trsf);
			}

			// Выстрелов за кадр может быть несколько — перерисовка общая,
			// её делает Redraw() игрового кадра
			_aisContext()->Display(aisShape, Standard_False);
			_frameDirty++;
		}

		// Ориентация: нос снаряда вдоль вектора полёта. Тот же базис
		// right/fwd/up, что у хвоста в MoveSegment — локальная Y модели
		// смотрит по курсу. Фолбэк-сферу (если модель задана) не вертим —
		// только перенос.
		void MoveProjectile(int index, double x, double y, double z)
		{
			if (index < 0 || index >= (int)_projectiles->size()) return;
			if ((*_projectiles)[index].IsNull()) return;

			// Страховка: если кэш короче списка (кто-то создал снаряд мимо
			// AddProjectileAt), добираем записи до индекса вместо падения/сноса.
			while ((int)_projApplied->size() <= index)      _projApplied->push_back(gp_Pnt(1e9, 1e9, 1e9));
			while ((int)_projectilePos->size() <= index)    _projectilePos->push_back(gp_Pnt(x, y, z));
			while ((int)_projectileDirs->size() <= index)   _projectileDirs->push_back(gp_Vec(0, 0, 1));

			// Guard: позиция не изменилась — матрица уже актуальна. Без него
			// интерполяция в паузе/gameover пачкала вью каждый кадр, и
			// ленивый Redraw не мог скипнуть.
			if (index < (int)_projApplied->size())
			{
				const gp_Pnt& applied = (*_projApplied)[index];
				if (std::abs(x - applied.X()) < 1e-9 &&
					std::abs(y - applied.Y()) < 1e-9 &&
					std::abs(z - applied.Z()) < 1e-9)
					return;
			}
			(*_projApplied)[index] = gp_Pnt(x, y, z);

			gp_Pnt newPos(x, y, z);
			(*_projectilePos)[index] = newPos;

			gp_Vec dir = (*_projectileDirs)[index];
			double len = dir.Magnitude();
			gp_Trsf trsf;

			if (len > 1e-6)
			{
				gp_Dir fwd(dir);
				gp_Dir upRef(0, 0, 1);
				if (std::abs(fwd.Z()) > 0.999) upRef = gp_Dir(0, 1, 0);

				gp_Dir right = fwd.Crossed(upRef);
				gp_Dir up = gp_Dir(right.Crossed(fwd));

				trsf.SetValues(
					right.X(), fwd.X(), up.X(), newPos.X(),
					right.Y(), fwd.Y(), up.Y(), newPos.Y(),
					right.Z(), fwd.Z(), up.Z(), newPos.Z());
			}
			else
				trsf.SetTranslation(gp_Vec(gp_Pnt(0, 0, 0), newPos));

			(*_projectiles)[index]->SetLocalTransformation(trsf);
			_frameDirty++;
		}

		void RemoveProjectileAt(int index)
		{
			if (index < 0) return;

			// Проверка на существование векторов
			if (!_projectiles || !_projectilePos || !_projectileDirs || !_projApplied)
				return;

			// Bounds check: индекс может указывать за конец списка,
			// если снаряды уже частично удалены — доступ был бы out of bounds
			if (index >= (int)_projectiles->size()) return;

			if (!(*_projectiles)[index].IsNull() && !_aisContext().IsNull())
				_aisContext()->Erase((*_projectiles)[index], Standard_False);
			_projectiles->erase(_projectiles->begin() + index);
			if (index < (int)_projectilePos->size())
				_projectilePos->erase(_projectilePos->begin() + index);
			if (index < (int)_projectileDirs->size())
				_projectileDirs->erase(_projectileDirs->begin() + index);
			if (index < (int)_projApplied->size())                      
				_projApplied->erase(_projApplied->begin() + index);
			_frameDirty++;
		}

		void ClearProjectiles()
		{
			// ЗАЩИТА: если вектор не создан — просто выходим
			if (!_projectiles || !_projectilePos || !_projectileDirs || !_projApplied)
			{
				System::Diagnostics::Trace::WriteLine("[WARN] ClearProjectiles: один из векторов не инициализирован (nullptr)!");
				return;
			}

			for (auto& p : *_projectiles)
				if (!p.IsNull() && !_aisContext().IsNull())
					_aisContext()->Erase(p, Standard_False);
			_projectiles->clear();
			_projectilePos->clear();
			_projectileDirs->clear();
			_projApplied->clear();
			_frameDirty++;
		}

		// ═══════════════════════════════════════════════════════════════
		// БЛОК 13. КАМЕРA: режимы, слежение, ввод, трансформации вью
		// ═══════════════════════════════════════════════════════════════

		// Колёсный зум: factor > 1 — приблизить, factor < 1 — отдалить.
		// Работаем напрямую со Scale камеры: старый Zoom(x1,y1,x2,y2)
		// использует только длину вектора и не различает направление колеса.
		void ZoomBy(double factor)
		{
			if (_view().IsNull()) return;
			Handle(Graphic3d_Camera) cam = _view()->Camera();

			double newScale = cam->Scale() / factor;         // scale меньше — вид ближе

			// Пределы: минимум ~2 единицы мира (достаточно, чтобы рассмотреть корабль
			// в деталях), максимум — арена с запасом
			double minScale = 2.0;
			double maxScale = _arenaHalf > 0.0 ? _arenaHalf * 4.0 : 2000.0;
			if (newScale < minScale) newScale = minScale;
			if (newScale > maxScale) newScale = maxScale;

			cam->SetScale(newScale);
			_frameDirty++;
			_view()->Redraw();
		}

		void Pan(int x, int y)
		{
			if (!_view().IsNull()) _view()->Pan(x, y);
			_frameDirty++;
		}

		void Rotate(int x, int y)
		{
			if (!_view().IsNull()) _view()->Rotation(x, y);
			_frameDirty++;
		}

		void StartHeadOrbit(int x, int y)
		{
			if (_view().IsNull()) return;
			if (_positions == nullptr || _positions->empty()) return;

			Handle(Graphic3d_Camera) cam = _view()->Camera();
			cam->SetCenter((*_positions)[0]);   // ось вращения — голова змейки
			_frameDirty++;

			_view()->StartRotation(x, y);
		}

		void StartRotate(int x, int y)
		{
			if (!_view().IsNull()) _view()->StartRotation(x, y);
		}


		///// !!!!!!!!!!!!!!!!!!!!!!!!!!!!Важно _view()->RedrawImmediate(); НЕ _view()->Redraw();
		void RedrawImmediate()
		{
			if (!_view().IsNull()) _view()->RedrawImmediate(); 
		}

		void Redraw()
		{			
			static int dbgRedraw = 0;      // кадров с реальной перерисовкой
			static int dbgSkipped = 0;     // кадров-пропусков (грязи не было)

			if (_frameDirty == 0)
			{
				_aisContext()->UpdateCurrentViewer(); 
				++dbgSkipped;
				return;
			}
			else
			{
				++dbgRedraw;
				if (!_aisContext().IsNull())
					_aisContext()->UpdateCurrentViewer();
			}
			_frameDirty = 0;   // сброс в любом случае: грязь копится заново каждый кадр

			double dbgSpan = (System::DateTime::UtcNow - _dbgTrsfLast).TotalSeconds;
			if (dbgSpan >= 1.0)
			{
				System::Diagnostics::Trace::WriteLine(
					System::String::Format(
						"[Trsf] кристаллы: {0} | мины: {1} | сегменты: {2} | прочие: {3} | redraw: {4} | скип: {5}",
						_dbgTrsfCrystal, _dbgTrsfMine, _dbgTrsfSeg, _dbgTrsfOther,
						dbgRedraw, dbgSkipped));
				AuditScene();
				_dbgTrsfCrystal = _dbgTrsfMine = _dbgTrsfSeg = _dbgTrsfOther = 0;
				dbgRedraw = dbgSkipped = 0;
				_dbgTrsfLast = System::DateTime::UtcNow;
			}
		}		

		void FitScene()
		{
			if (!_view().IsNull())
			{
				_view()->FitAll();
				_view()->ZFitAll();
				_view()->Redraw();
			}
		}

		void SetBackgroundColor(int r, int g, int b)
		{
			if (!_view().IsNull())
				_view()->SetBackgroundColor(Quantity_TOC_RGB, (float)r / 255, (float)g / 255, (float)b / 255);
		}

		

		void SetOrientation(double fx, double fy, double fz,
			double ux, double uy, double uz)
		{
			double dlen = sqrt(fx * fx + fy * fy + fz * fz);
			if (dlen > 0.0) { _dirX = fx / dlen; _dirY = fy / dlen; _dirZ = fz / dlen; }
			double ulen = sqrt(ux * ux + uy * uy + uz * uz);
			if (ulen > 0.0) { _upX = ux / ulen; _upY = uy / ulen; _upZ = uz / ulen; }

			// Свет сверху-позади-сбоку относительно корабля: источник на
			// S = P − f·A + u·B + r·C, луч идёт из S в P → направление
			// dir = f·A − u·B − r·C. Коэффициенты — константы прокси ниже.
			if (!_sunLight().IsNull())
			{
				gp_Vec f(_dirX, _dirY, _dirZ);
				gp_Vec u(_upX, _upY, _upZ);
				gp_Vec r = f.Crossed(u);

				static const double LightBack = 1.0;   // насколько позади
				static const double LightUp = 1.2;   // насколько выше (главный вклад)
				static const double LightSide = 0.6;   // насколько сбоку

				gp_Vec dir = f * LightBack - u * LightUp - r * LightSide;
				_sunLight()->SetDirection(gp_Dir(dir.X(), dir.Y(), dir.Z()));
			}
		}

		void ToggleViewMode()
		{
			_viewMode = (_viewMode == 0) ? 1 : 0;
			_viewMode == 1 ? SetCockpitHide(true) : SetCockpitHide(false);
		}

		void SetViewMode(int mode)
		{
			if (mode == 0 || mode == 1)
			{
				_viewMode = mode;
				_viewMode == 1 ? SetCockpitHide(true) : SetCockpitHide(false);
			}
		}

		bool IsCockpitView() { return _viewMode == 1; }

		
		void FollowHead(int headIndex)
		{
			FollowHead(headIndex, false);
		}
		void FollowHead(int headIndex, bool snap)
		{
			if (headIndex < 0 || _snakeSegments == nullptr) return;
			if ((size_t)headIndex >= _snakeSegments->size()) return;
			if (_view().IsNull()) return;

			double cx = (*_positions)[headIndex].X();
			double cy = (*_positions)[headIndex].Y();
			double cz = (*_positions)[headIndex].Z();

			double camBack, camUp, lookAhead, fov, lerpSpeed;

			if (_viewMode == 1)
			{
				// Кабина
				camBack = 3.5;      // глаз за кормой корпуса — геометрия корабля
									// больше не пересекает плоскость глаза
				camUp = 1.5;        // чуть ниже оси — корма в кадре видна, нос не прячется
				lookAhead = 30.0;   // далеко вперёд — хороший обзор арены
				fov = 75.0;         // широкое поле зрения
				lerpSpeed = 1.0;    // быстрый лерп, кабина не отстаёт от поворотов
			}
			else
			{
				// Дефолт
				camBack = 10.0;
				camUp = 3.0;
				lookAhead = 10.0;
				fov = 45.0;
				lerpSpeed = 0.05;
			}
			if (snap) lerpSpeed = 1.0;

			// Геометрия камеры жёсткая: глаз на фиксированном отлёте и высоте,
			// взгляд строго по курсу. Никакого лерпа — плавность даёт
			// интерполяция позиций змейки на стороне C#.
			Handle(Graphic3d_Camera) cam = _view()->Camera();

			// Долг поворота: сколько камера довернула за последние кадры.
			// Куллинг добавляет его к конусу — заморозка учитывает довернувшуюся
			// камеру, иначе объект, честно замороженный за конусом, после
			// поворота оказывается краем в кадре (остаточные призраки в кабине).
			// Ставим здесь, до веток jump/lerp: долг должен считаться каждый кадр,
			// даже когда guard ниже прерывает метод.
			gp_Vec fdNow(cam->Eye(), cam->Center());
			if (fdNow.Magnitude() > 1e-12)   // свежая камера: глаз == центр — пропускаем кадр
				fdNow.Normalize();
			else
				fdNow = gp_Vec(0.0, 0.0, 1.0);

			static double s_prevFx = 0.0, s_prevFy = 0.0, s_prevFz = 0.0;
			static bool s_prevValid = false;
			if (s_prevValid)
			{
				double d = fdNow.X() * s_prevFx + fdNow.Y() * s_prevFy + fdNow.Z() * s_prevFz;
				if (d < 1.0)
					_camDebt = min(_camDebt + acos(max(-1.0, min(1.0, d))), 1.8);
			}
			s_prevValid = true;
			s_prevFx = fdNow.X(); s_prevFy = fdNow.Y(); s_prevFz = fdNow.Z();
			_camDebt *= 0.9;   // затухание: камера перестала крутиться — долг стекает

			// FOV меняется только со сменой режима — не ставим его каждый кадр
			static double s_lastFov = -1.0;
			if (abs(fov - s_lastFov) > 1e-9)
			{
				cam->SetFOVy(fov);
				s_lastFov = fov;
			}

			// Плоскости отсечения: в кабине глаз в ~2.9 юнитах от головы,
			// сегменты ботов пролетают вплотную — дефолтный zNear (порядка
			// единицы) срезал геометрию у глаза («проваливается и появляется»).
			// Сверяемся с фактическим состоянием камеры, а не со статикой —
			// если камеру пересоздали (ресайз, пауза, меню), дефолтный
			// zNear вернётся, и нужно переставить плоскости заново.
			// v2.0: плоскости по режиму. В кабине far 400 достаточно
			// (диагональ арены ~200 с запасом) — соотношение far/near падает
			// с 13000 до 8000, z-буфер на ближних дистанциях точнее втрое,
			// z-файтинг корпуса с сегментами уходит. В дефолте near 0.5 —
			// глаз в 10 юнитах, ближе 0.5 ничего нормального не бывает,
			// точность глубины выигрывает ещё сильнее (2400 против 5333)
			double zNear = (_viewMode == 1) ? 0.1 : 0.5;
			double zFar = (_viewMode == 1) ? 200.0 : 1200.0;
			if (abs(cam->ZNear() - zNear) > 1e-6 ||
				abs(cam->ZFar() - zFar) > 1e-6)
			{
				cam->SetZRange(zNear, zFar);
				_frameDirty++;
			}

			// ПРАВКА 1: смена режима и snap — мгновенная установка камеры.
			// Без этого лерп-камера «дотекает» от старого ракурса: глаз при
			// переключении вида едет из старой точки, а конус куллинга за
			// этот кадр уже посчитан по новой оси — рассинхрон.
			static int s_lastMode = -1;
			static bool s_lastSnap = false;
			bool jump = (_viewMode != s_lastMode) || (snap && !s_lastSnap);
			s_lastMode = _viewMode;
			s_lastSnap = snap;

			// Eye = голова - forward*camBack + up*camUp
			double desiredEyeX = cx - _dirX * camBack + _upX * camUp;
			double desiredEyeY = cy - _dirY * camBack + _upY * camUp;
			double desiredEyeZ = cz - _dirZ * camBack + _upZ * camUp;

			// At = голова + forward*lookAhead
			double desiredAtX = cx + _dirX * lookAhead;
			double desiredAtY = cy + _dirY * lookAhead;
			double desiredAtZ = cz + _dirZ * lookAhead;

			if (jump)
			{
				// Мгновенный прыжок: режим сменился или это снап после ресета
				cam->SetEye(gp_Pnt(desiredEyeX, desiredEyeY, desiredEyeZ));
				cam->SetCenter(gp_Pnt(desiredAtX, desiredAtY, desiredAtZ));
				cam->SetUp(gp_Dir(_upX, _upY, _upZ));
				_camDebt = 0.0;   // телепорт камеры — накопленный долг недействителен
				_frameDirty++;
				_camEyeX = desiredEyeX; _camEyeY = desiredEyeY; _camEyeZ = desiredEyeZ;
				_camDirX = _dirX; _camDirY = _dirY; _camDirZ = _dirZ;

				// Смена режима — скрытие/восстановление прямо здесь,
				// иначе один кадр висит со стёртыми сегментами
				if (_viewMode == 1)
				{
					UpdateCockpitHide(desiredEyeX, desiredEyeY, desiredEyeZ, _dirX, _dirY, _dirZ);
					UpdateBotTailsNearCockpit();
				}
				else
				{
					RestoreCockpitHidden();
					RestoreBotTails();
				}
				return;
			}

			// Кабина: скрытие ближних сегментов по дистанции до глаза.
			// Стоит ДО guard'а: сегменты двигаются каждый тик, даже когда
			// камера стоит, — guard обязан их пропускать. И обрабатываем
			// выход из кабины: стёртые в кабине сегменты обязаны вернуться
			{
				gp_Pnt eyeNow = cam->Eye();
				FixHaloLayers();   // ореолы всегда в своём слое, даже после пересоздания
				if (_viewMode == 1)
				{
					//UpdateCockpitHide(eyeNow.X(), eyeNow.Y(), eyeNow.Z(),
						//_dirX, _dirY, _dirZ);
					UpdateBotTailsNearCockpit();
				}
				else if (_cockpitHidden != nullptr)
				{
					// Вышли из кабины — вернуть всё скрытое
					/*for (int i = 0; i < _cockpitHidden->Length && i < (int)_snakeSegments->size(); ++i)
					{
						if (_cockpitHidden[i] && !(*_snakeSegments)[i].IsNull())
							_aisContext()->Display((*_snakeSegments)[i], Standard_False);
					}
					_cockpitHidden = nullptr;*/
					//RestoreCockpitHidden();
				}
			}

			// 3. Текущие позиции
			gp_Pnt currentEye = cam->Eye();
			gp_Pnt currentAt = cam->Center();

			// Лерп глаза. Центр лерпим ТОЖЕ (правка 2): раньше newAt
			// вычислялся и выбрасывался — в SetCenter уходил мгновенный
			// desiredAt, взгляд дёргался относительно отстающего глаза.
			double newEyeX = currentEye.X() + (desiredEyeX - currentEye.X()) * lerpSpeed;
			double newEyeY = currentEye.Y() + (desiredEyeY - currentEye.Y()) * lerpSpeed;
			double newEyeZ = currentEye.Z() + (desiredEyeZ - currentEye.Z()) * lerpSpeed;

			double newAtX = currentAt.X() + (desiredAtX - currentAt.X()) * lerpSpeed;
			double newAtY = currentAt.Y() + (desiredAtY - currentAt.Y()) * lerpSpeed;
			double newAtZ = currentAt.Z() + (desiredAtZ - currentAt.Z()) * lerpSpeed;

			// Guard: камера не сдвинулась и up не изменился — не трогаем вью,
			// Redraw этого кадра останется «чистым».
			static double s_lastUpX = 1e9, s_lastUpY = 1e9, s_lastUpZ = 1e9;
			const double eps = 1e-6;
			if (std::abs(newEyeX - currentEye.X()) < eps &&
				std::abs(newEyeY - currentEye.Y()) < eps &&
				std::abs(newEyeZ - currentEye.Z()) < eps &&
				std::abs(newAtX - currentAt.X()) < eps &&
				std::abs(newAtY - currentAt.Y()) < eps &&
				std::abs(newAtZ - currentAt.Z()) < eps &&
				std::abs(_upX - s_lastUpX) < eps &&
				std::abs(_upY - s_lastUpY) < eps &&
				std::abs(_upZ - s_lastUpZ) < eps)
				return;
			s_lastUpX = _upX; s_lastUpY = _upY; s_lastUpZ = _upZ;

			// ПРАВКА 3: ставим ЛЕРПНУТЫЙ центр, а не мгновенный desiredAt
			cam->SetEye(gp_Pnt(newEyeX, newEyeY, newEyeZ));
			cam->SetCenter(gp_Pnt(newAtX, newAtY, newAtZ));
			cam->SetUp(gp_Dir(_upX, _upY, _upZ));
			_frameDirty++;

			_camEyeX = newEyeX; _camEyeY = newEyeY; _camEyeZ = newEyeZ;
			_camDirX = _dirX;   _camDirY = _dirY;   _camDirZ = _dirZ;			
		}

		// Шлюз для C#. Исполнителей два: UpdateCockpitHide (каждый кадр в кабине)
		// и RestoreCockpitHidden (выход из кабины). Метод не должен сам трогать
		// флаги, кроме сброса при входе: пусть первый UpdateCockpitHide
		// расставит скрытие заново с чистого состояния
		void SetCockpitHide(bool on)
		{
			if (on) _cockpitHidden = nullptr;    // старт с чистого
			else    RestoreCockpitHidden();      // выход: вернуть скрытое
		}

		// Регистрация намеренно скрытого слота. Все «служебные» скрытия
		// сходятся сюда: закреплённые слоты CockpitHide не показывает никогда
		void PinSegmentHidden(int index)
		{
			if (IsPinned(index)) return;
			if (_cockpitPinnedCount >= _cockpitPinned->Length)
			{
				array<int>^ grown = gcnew array<int>(_cockpitPinned->Length * 2);
				for (int k = 0; k < _cockpitPinned->Length; ++k) grown[k] = _cockpitPinned[k];
				_cockpitPinned = grown;
			}
			_cockpitPinned[_cockpitPinnedCount++] = index;
		}

		bool IsPinned(int index)
		{
			for (int k = 0; k < _cockpitPinnedCount; ++k)
				if (_cockpitPinned[k] == index) return true;
			return false;
		}

		void FixHaloLayers()
		{
			if (_aisContext().IsNull()) return;

			for (auto& h : *_crystalHalos)
				if (!h.IsNull()) h->SetZLayer(Graphic3d_ZLayerId_Top);
			for (auto& h : *_botShieldHalo)
				if (!h.IsNull()) h->SetZLayer(Graphic3d_ZLayerId_Top);
			for (auto& h : *_botBoostHalo)
				if (!h.IsNull()) h->SetZLayer(Graphic3d_ZLayerId_Top);
			if (!_shipShield().IsNull()) _shipShield()->SetZLayer(Graphic3d_ZLayerId_Top);
			if (!_shipBoost().IsNull())  _shipBoost()->SetZLayer(Graphic3d_ZLayerId_Top);
		}

		// Кабина: скрытие только ближних кусков ПЕРЕД глазом. Кусок сбоку
		// или за спиной вид не загораживает — прятать его не нужно: он и был
		// тем самым «пропавшим куском». Радиусы ужаты до реальной помехи,
		// конус не даёт прятать борта и хвост, уходящий в сторону
		void UpdateCockpitHide(double eyeX, double eyeY, double eyeZ,
			double fx, double fy, double fz)
		{
			if (_aisContext().IsNull() || _snakeSegments == nullptr) return;

			// Чистая дистанционная прозрачность, без конуса: корпус жёсткий,
			// дистанции глаз→сегменты при манёврах не меняются — значение
			// выставляется один раз и не дёргается. Конус убран: именно его
			// граница давала мерцание при поворотах
			const double hideD = 3.2;   // ближе — почти невидим
			const double fadeD = 6.0;   // дальше — плотный; между — линейный спад
			int segCount = static_cast<int>(_snakeSegments->size());

			if (_cockpitTrLast == nullptr || _cockpitTrLast->Length != segCount)
			{
				array<double>^ fresh = gcnew array<double>(segCount);
				for (int i = 0; i < segCount; ++i) fresh[i] = -1.0;
				_cockpitTrLast = fresh;
			}

			const int kBotBase = 10000;

			for (int i = 0; i < segCount; ++i)
			{
				if (i >= kBotBase) continue;
				if ((*_snakeSegments)[i].IsNull()) continue;

				if (IsPinned(i))
				{
					if (_cockpitTrLast[i] < 0.0)
					{
						_cockpitTrLast[i] = 0.0;
						_aisContext()->Erase((*_snakeSegments)[i], Standard_False);
					}
					continue;
				}

				double px = (*_positions)[i].X();
				double py = (*_positions)[i].Y();
				double pz = (*_positions)[i].Z();
				double dx = px - eyeX, dy = py - eyeY, dz = pz - eyeZ;
				double d = System::Math::Sqrt(dx * dx + dy * dy + dz * dz);

				double tr;
				if (d <= hideD)      tr = 1.0;
				else if (d >= fadeD) tr = 0.0;
				else                 tr = 1.0 * (fadeD - d) / (fadeD - hideD);

				if (_cockpitTrLast[i] < 0.0 || System::Math::Abs(tr - _cockpitTrLast[i]) > 0.02)
				{
					_cockpitTrLast[i] = tr;
					_aisContext()->SetTransparency((*_snakeSegments)[i], tr, Standard_True);
					_frameDirty++;
				}
			}
		}

		static bool _tailHideOn = true;						// тумблер (клавиша 2)
		static const double kTailHideRadius = 5.0;			// стереть: ближе этого
		static const double kTailKeepRadius = 7.5;			// вернуть: только дальше этого
		static array<bool>^ _tailHiddenState = nullptr;		// спрятан ли слот этим механизмом

		void EnsureTailState()
		{
			int need = 10000 + 4 * 512;
			if (_tailHiddenState == nullptr || _tailHiddenState->Length < need)
				_tailHiddenState = gcnew array<bool>(need);
		}

		void UpdateBotTailsNearCockpit()
		{
			if (!_tailHideOn || _aisContext().IsNull()) return;
			if (_view().IsNull()) return;
			Handle(Graphic3d_Camera) cam = _view()->Camera();
			if (cam.IsNull()) return;

			// Глаз берём из фактической камеры — как и раньше
			const gp_Pnt eye(cam->Eye().X(), cam->Eye().Y(), cam->Eye().Z());

			EnsureTailState();
			int hidden = 0, restored = 0;
			for (int id = 10000; id < 10000 + 4 * 512; ++id)
			{
				if (id >= static_cast<int>(_snakeSegments->size())) break;
				if (id % 512 < 2) continue;
				if ((*_snakeSegments)[id].IsNull()) continue;

				double dx = (*_positions)[id].X() - eye.X();
				double dy = (*_positions)[id].Y() - eye.Y();
				double dz = (*_positions)[id].Z() - eye.Z();
				double d2 = dx * dx + dy * dy + dz * dz;

				bool isNear = d2 < kTailHideRadius * kTailHideRadius;
				bool isFar = d2 > kTailKeepRadius * kTailKeepRadius;

				if (isNear && !_tailHiddenState[id])
				{
					_aisContext()->Erase((*_snakeSegments)[id], Standard_False);
					_tailHiddenState[id] = true;
					++hidden;
				}
				else if (isFar && _tailHiddenState[id])
				{
					_aisContext()->Display((*_snakeSegments)[id], Standard_False);
					_tailHiddenState[id] = false;
					++restored;
				}
			}
			if (hidden || restored)
			{
				_aisContext()->UpdateCurrentViewer();
				_frameDirty++;
				System::Diagnostics::Trace::WriteLine(System::String::Format(
					"[TailHide] спрятано {0} | возвращено {1}", hidden, restored));
			}
		}

		void ToggleBotTailHide()
		{
			_tailHideOn = !_tailHideOn;
			if (!_tailHideOn)
			{
				RestoreBotTails();
				_aisContext()->UpdateCurrentViewer();
			}
			System::Diagnostics::Trace::WriteLine(System::String::Format(
				"[TailHide] вкл={0}", _tailHideOn));
		}

		// Возврат всех хвостов ботов, стёртых кабиной (пины 0–1 не трогаем)
		void RestoreBotTails()
		{
			if (_aisContext().IsNull()) return;
			EnsureTailState();
			for (int id = 10000; id < 10000 + 4 * 512; ++id)
			{
				if (id >= static_cast<int>(_snakeSegments->size())) break;
				if (!_tailHiddenState[id]) continue;
				if ((*_snakeSegments)[id].IsNull()) continue;
				_aisContext()->Display((*_snakeSegments)[id], Standard_False);
				_tailHiddenState[id] = false;
			}
		}

		// Выход из кабины: вернуть всё скрытое, сбросить состояние
		void RestoreCockpitHidden()
		{
			if (_aisContext().IsNull() || _snakeSegments == nullptr) return;
			if (_cockpitTrLast == nullptr) return;
			for (int i = 0; i < _cockpitTrLast->Length && i < (int)_snakeSegments->size(); ++i)
			{
				if (_cockpitTrLast[i] <= 0.0) continue;
				if ((*_snakeSegments)[i].IsNull()) continue;
				if (IsPinned(i)) continue;   // пины остаются стёртыми
				_aisContext()->SetTransparency((*_snakeSegments)[i], 0.0, Standard_True);
				_cockpitTrLast[i] = 0.0;
			}
			_cockpitTrLast = nullptr;
		}

		// ═══════════════════════════════════════════════════════════════
		// БЛОК 14. ПРОЕКЦИЯ В ЭКРАН (HUD)
		// ═══════════════════════════════════════════════════════════════
		//Скалярное произведение viewDir · toPoint — это проверка «перед камерой или за ней».
		// Если точка за глазом, проекция математически «вывернута» и её координаты 
		// бессмысленны — флаг inFront предупреждает об этом.Обратите внимание : 
		// _view()->Project возвращает координаты с origin в левом нижнем углу, 
		// а WPF считает от левого верхнего — поэтому в 
		// C# понадобится sy = height - sy.
		// Проекция 3D-точки в пиксели вьюпорта.
		// inFront = true, если точка перед камерой.
		bool ProjectToScreen(double x, double y, double z,
			int% sx, int% sy, bool% inFront)
		{
			inFront = false;
			if (_view().IsNull()) return false;

			Handle(Graphic3d_Camera) cam = _view()->Camera();
			gp_Pnt eye = cam->Eye();
			gp_Vec viewDir(eye, cam->Center());
			gp_Vec toPoint(x - eye.X(), y - eye.Y(), z - eye.Z());

			if (viewDir.Dot(toPoint) <= 0)
				return true; // сзади — вызов валиден, но inFront=false

			inFront = true;

			Standard_Real px, py;
			_view()->Project(x, y, z, px, py);
			sx = (int)px;
			sy = (int)py;   // origin — левый НИЖНИЙ угол; в WPF перевернём
			return true;
		}

		bool InView(double px, double py, double pz)
		{
			return InView(px, py, pz, 1e9, 0.0);
		}

		bool InView(double px, double py, double pz, double maxDist)
		{
			return InView(px, py, pz, maxDist, 0.0);
		}

		bool InView(double px, double py, double pz, double maxDist, double objRadius)
		{
			if (!_cullEnabled) return true;
			if (_view().IsNull()) return true;   // камеры нет — не отсекаем

			Handle(Graphic3d_Camera) cam = _view()->Camera();
			gp_Pnt eye = cam->Eye();
			gp_Vec fwd(cam->Eye(), cam->Center());   // вектор от центра к глазу
			fwd.Normalize();

			double dx = px - eye.X();
			double dy = py - eye.Y();
			double dz = pz - eye.Z();
			double dist = sqrt(dx * dx + dy * dy + dz * dz);

			// Близкая геометрия не замораживается никогда: у глаза угловая
			// проверка вырождена (радиус объекта сопоставим с дистанцией),
			// цена ошибки — исчезнувший кусок кадра. Близких объектов мало,
			// куллинг дальше 10 юнитов продолжает работать
			if (dist < 10.0) return true;

			if (dist > maxDist) return false;
			if (dist < 1e-9) return true;

			// Угловой радиус объекта: сфера радиуса R на дистанции dist торчит
			// в конус на угол asin(R/dist). Конус расширяется на него — заморозка
			// безопасна, только если вся сфера вне кадра, а не только её центр.
			// Для близких объектов (R/dist -> 1) asin -> 90°, порог уходит ниже
			// нуля — объект всегда считается видимым и всегда обновляется.
			double alpha = asin(min(1.0, objRadius / dist));
			// + _camDebt: запас на поворот камеры между тиками — объект,
			// замороженный с этим запасом, не войдёт в кадр при доверте.
			double limit = cos((70.0 * M_PI / 180.0) + alpha + _camDebt);

			return (dx * fwd.X() + dy * fwd.Y() + dz * fwd.Z()) / dist > limit;
		}
		
		// ═══════════════════════════════════════════════════════════════
		// БЛОК 15. СБОРКА КОРАБЛЯ: кадр, размещение, подгонка, покраска
		// ═══════════════════════════════════════════════════════════════
		//Методы для сборки корабля
		
		// Кадр (позиция + forward + up) → gp_Trsf. Общий для головы (MoveHead)
		// и корабля (PlaceShip): локальный X — right, Y — forward, Z — up.
		gp_Trsf TrsfFromFrame(double x, double y, double z,
			double fx, double fy, double fz,
			double ux, double uy, double uz)
		{
			gp_Dir fwd(fx, fy, fz);
			gp_Dir up(ux, uy, uz);
			gp_Dir right(fwd.Crossed(up));
			up = gp_Dir(right.Crossed(fwd));

			gp_Trsf trsf;
			trsf.SetValues(
				right.X(), fwd.X(), up.X(), x,
				right.Y(), fwd.Y(), up.Y(), y,
				right.Z(), fwd.Z(), up.Z(), z);
			return trsf;
		}
		
		// Разместить корабль целиком: общий кадр головы × подгоночная трансформация части.
		// Двигатель мерцает синусоидой — как подсветка стен, но по цвету модели.
		void PlaceShip(double x, double y, double z,
					   double fx, double fy, double fz,
					   double ux, double uy, double uz,
					   double timeSec)
		{
			// Корабль стоит на месте и курс не меняется — вся его геометрия
			// уже в актуальном состоянии, повторная установка только пачкает.
			static double s_lx = 1e9, s_ly = 1e9, s_lz = 1e9;
			static double s_lfx = 1e9, s_lfy = 1e9, s_lfz = 1e9;
			static double s_lux = 1e9, s_luy = 1e9, s_luz = 1e9;
			static double s_ltime = -1e9;

			if (std::abs(x - s_lx) < 1e-9 && std::abs(y - s_ly) < 1e-9 &&
				std::abs(z - s_lz) < 1e-9 &&
				std::abs(fx - s_lfx) < 1e-9 && std::abs(fy - s_lfy) < 1e-9 &&
				std::abs(fz - s_lfz) < 1e-9 &&
				std::abs(ux - s_lux) < 1e-9 && std::abs(uy - s_luy) < 1e-9 &&
				std::abs(uz - s_luz) < 1e-9 &&
				std::abs(timeSec - s_ltime) < 1e-9)
				return;

			s_lx = x; s_ly = y; s_lz = z;
			s_lfx = fx; s_lfy = fy; s_lfz = fz;
			s_lux = ux; s_luy = uy; s_luz = uz;
			s_ltime = timeSec;

			gp_Trsf head = TrsfFromFrame(x, y, z, fx, fy, fz, ux, uy, uz);

			const int botShipIdBase = 60;   // боты держат свои части сами (PlaceBotShip)

			for (NCollection_DataMap<int, Handle(AIS_Shape)>::Iterator it(*_shipParts);
				it.More(); it.Next())
			{
				if (it.Key() >= botShipIdBase) continue;   // части ботов — вне кадра игрока
				if (!_fitTrsf->IsBound(it.Key())) continue;

				it.Value()->SetLocalTransformation(head.Multiplied((*_fitTrsf)(it.Key())));
				_dbgTrsfOther++; _frameDirty++;
			}

			// Корабль = голова: держим слот 0 в курсе для камеры (FollowHead)
			// и для ориентации хвоста (MoveSegment читает positions[0])
			if (!_snakeSegments->empty() && (*_snakeSegments)[0].IsNull())
			{
				(*_positions)[0] = gp_Pnt(x, y, z);
				(*_segmentDirs)[0] = gp_Vec(fx, fy, fz);
			}

			if (!_enginePart().IsNull())
			{
				const double freq = 5.0;                       // Гц мерцания
				double k = 0.5 + 0.5 * sin(timeSec * 2.0 * M_PI * freq);
				_enginePart()->SetColor(Quantity_Color(
					_engineGlowR * (0.55 + 0.45 * k),
					_engineGlowG * (0.65 + 0.35 * k),
					_engineGlowB,
					Quantity_TOC_RGB));
				_enginePart()->SetTransparency(0.2 + 0.3 * k);
				_dbgTrsfOther++; _frameDirty++;
			}

			// Ореол садится на общий кадр корабля.
			// В кабине (viewMode==1) глаз стоит в ~2,9 от центра корабля — если радиус
			// клетки больше, глаз попадает внутрь: клетка заполняет экран и мерцает
			// на границе. Сжимаем гало до радиуса < 2,4 (фактор 0,70 от 3,4) —
			// глаз всегда снаружи, купол остаётся видимым эффектом защиты
			if (_shipShieldOn && !_shipShield().IsNull())
			{
				// Вращение кокона вокруг локальной вертикали корабля: ось (0,0,1)
				// в локальных координатах (X=right, Y=fwd, Z=up). Угол общий
				// с кристаллами — весь «живой» слой арены крутится в ногу.
				gp_Trsf spin;
				spin.SetRotation(gp_Ax1(gp_Pnt(0, 0, 0), gp_Dir(0, 0, 1)), _spinAngle);

				if (_viewMode == 1)
				{
					// Масштаб вокруг нуля (геометрия центрирована), затем кадр корабля.
					// Масштаб и вращение вокруг одной точки коммутируют — порядок в паре не важен
					gp_Trsf shrink;
					shrink.SetScale(gp_Pnt(0, 0, 0), 0.70);
					_shipShield()->SetLocalTransformation(head.Multiplied(spin.Multiplied(shrink)));
				}
				else
					_shipShield()->SetLocalTransformation(head.Multiplied(spin));

				_dbgTrsfOther++; _frameDirty++;
			}

			if (_shipBoostOn && !_shipBoost().IsNull())
			{
				gp_Trsf spin;
				spin.SetRotation(gp_Ax1(gp_Pnt(0, 0, 0), gp_Dir(0, 0, 1)), _spinAngle);

				if (_viewMode == 1)
				{
					gp_Trsf shrink;
					shrink.SetScale(gp_Pnt(0, 0, 0), 0.70);
					_shipBoost()->SetLocalTransformation(head.Multiplied(spin.Multiplied(shrink)));
				}
				else
					_shipBoost()->SetLocalTransformation(head.Multiplied(spin));

				_dbgTrsfOther++; _frameDirty++;
			}
		}
		
		// Корабль бота: тот же кадр головы × подгонка части, но только СВОИ id
		// (блок 60 + botId*10 .. +9). Без мерцания двигателя и щита — это
		// эффекты игрока. Камера FollowHead ботов не видит: она читает slot 0,
		// а ботовские сегменты живут на индексах 10000+.
		void PlaceBotShip(int botId, double x, double y, double z,
			double fx, double fy, double fz,
			double ux, double uy, double uz)
		{
			if (botId < 0 || botId > 15) return;

			// FIX BOT-SCALE: было s_last[4][9] — на 4 бота. При Count=15 botId 4..14
			// обращался к s_last[botId] ЗА ПРЕДЕЛЫ массива: guard-чтение из случайной
			// памяти + запись 72 байт в случайное место → порча соседних статических
			// полей (отсюда [Trsf] redraw=-1519253210) → ExecutionEngineException.
			// kMaxBotSlots должен совпадать с конструктором _botShieldHalo/_botBoostHalo.
			const int kMaxBotSlots = 32;
			if (botId < 0 || botId >= kMaxBotSlots) return;

			static double s_last[kMaxBotSlots][9];
			static bool s_init = false;
			if (!s_init)
			{
				for (int b = 0; b < kMaxBotSlots; ++b)
					for (int k = 0; k < 9; ++k) s_last[b][k] = 1e9;
				s_init = true;
			}
			double* l = s_last[botId];
			if (std::abs(x - l[0]) < 1e-9 && std::abs(y - l[1]) < 1e-9 &&
				std::abs(z - l[2]) < 1e-9 && std::abs(fx - l[3]) < 1e-9 &&
				std::abs(fy - l[4]) < 1e-9 && std::abs(fz - l[5]) < 1e-9 &&
				std::abs(ux - l[6]) < 1e-9 && std::abs(uy - l[7]) < 1e-9 &&
				std::abs(uz - l[8]) < 1e-9)
				return;
			l[0] = x; l[1] = y; l[2] = z; l[3] = fx; l[4] = fy; l[5] = fz;
			l[6] = ux; l[7] = uy; l[8] = uz;

			// Слоты головы бота держим свежими (от них первый видимый
			// сегмент строит ориентацию). Это блоки СЕГМЕНТОВ: 10000 + botId*512.
			const int kBotBase = 10000;
			const int kBotStride = 512;
			int headSlot = kBotBase + botId * kBotStride;

			if (headSlot < static_cast<int>(_snakeSegments->size()) &&
				(*_snakeSegments)[headSlot].IsNull())
			{
				(*_positions)[headSlot] = gp_Pnt(x, y, z);
				(*_segmentDirs)[headSlot] = gp_Vec(fx, fy, fz);
			}

			gp_Trsf head = TrsfFromFrame(x, y, z, fx, fy, fz, ux, uy, uz);

			// Части корабля — ДРУГИЕ id: 60 + botId*10 … +9. Фильтр по ним —
			// только по base/stride, к сегментным блокам отношения не имеет.
			const int base = 60 + botId * 10;
			const int stride = 10;

			// FIX PERF-BOTSHIP: итерация по всей _shipParts (65 частей) × 15 ботов × 60 Hz
			// = 58500 итераций/с. Прямой доступ по base+i через IsBound/Find (O(1) хэш) —
			// 10 × 15 × 60 = 9000 → −85% нагрузки. [Trsf] прочие упадёт с 3000-4000
			// обратно к ~1000, FPS перестанет проседать до 41.
			for (int id = base; id < base + stride; ++id)
			{
				if (!_shipParts->IsBound(id)) continue;
				if (!_fitTrsf->IsBound(id)) continue;
				Handle(AIS_Shape) part = _shipParts->Find(id);
				if (part.IsNull()) continue;

				part->SetLocalTransformation(head.Multiplied((*_fitTrsf)(id)));
				_dbgTrsfOther++; _frameDirty++;
			}

			// Ореолы тянутся за кораблём: без этого ореол замирает в точке подбора
			if (!(*_botShieldHalo)[botId].IsNull())
			{
				gp_Trsf tr; tr.SetTranslation(gp_Vec(x, y, z));
				_aisContext()->SetLocation((*_botShieldHalo)[botId], tr);
				_frameDirty++;
			}
			if (!(*_botBoostHalo)[botId].IsNull())
			{
				gp_Trsf tr; tr.SetTranslation(gp_Vec(x, y, z));
				_aisContext()->SetLocation((*_botBoostHalo)[botId], tr);
				_frameDirty++;
			}
		}

		// Цвет бота: красим все части корабля (60+botId*10 .. +9) и все
		// сегменты (10000+botId*512 .. +IdStride-1) одним цветом палитры.
		void SetBotColor(int botId, double r, double g, double b)
		{
			if (botId < 0 || botId > 15) return;
			Quantity_Color col(r, g, b, Quantity_TOC_RGB);

			// Только корпус: первый id блока корабля
			const int base = 60 + botId * 10;
			if (_shipParts->IsBound(base))
			{
				Handle(AIS_InteractiveObject) obj = _shipParts->Find(base);
				if (!obj.IsNull())
					obj->SetColor(col);
			}

			// Сегменты — весь блок бота
			// FIX BOT-COLOR-LEN: было +30, а Bot.MaxLength = 300. Хвост длиннее 30
			// сегментов оставался старым цветом. segMax = segBase + Bot.MaxLength.
			// Bot.MaxLength = 300 → цикл 300 итераций на бота × 15 = 4500/вызов.
			// SetBotColor вызывается редко (спавн/подбор) — приемлемо.
			const int segBase = 10000 + botId * 512;
			const int segMax = segBase + 300;   // Bot.MaxLength
			for (int i = segBase; i < segMax; ++i)
			{
				if (i >= static_cast<int>(_snakeSegments->size())) continue;
				if ((*_snakeSegments)[i].IsNull()) continue;
				(*_snakeSegments)[i]->SetColor(col);
			}
			_frameDirty++;
		}

		// Создать часть корабля из уже загруженной модели и поставить на сцену.
		// Трансформацию применит PlaceShip (общий кадр × _fitTrsf) в первом же кадре.
		bool AddShipPart(int id)
		{
			TopoDS_Shape* m = GetModel(id);
			if (m == nullptr) return false;

			Handle(AIS_Shape) ais = new AIS_Shape(*m);
			ais->SetDisplayMode(1);

			// Корпус игрока (id < 60): выигрывает тест глубины у хвостов ботов,
			// проходящих сквозь корабль — иначе куски корпуса «отрезаются»
			// на пересечениях. Офсет микроскопический, визуального сдвига нет
			//if (id < 60)
			//{
				ais->SetPolygonOffsets(1, 2.0f, 2.0f);   // 1 = Aspect_POLYGON_OFFSET_FILL
				System::Diagnostics::Trace::WriteLine(System::String::Format(
					"[AddShipPart] часть {0}: офсет применён", id));
			//}

			_shipParts->Bind(id, ais);
			if (id == 7) _enginePart() = ais;

			_aisContext()->Display(ais, Standard_False);
			_frameDirty++;
			return true;
		}

		// FIX GHOST: снять часть корабля со сцены. AddShipPart при повторном
		// вызове с тем же id кладёт в _shipParts новый хендл, а прежний объект
		// остаётся отображённым — мёртвый дубль корабля («призрак»)
		bool RemoveShipPart(int id)
		{
			if (!_shipParts->IsBound(id)) return false;
			Handle(AIS_Shape) ais = _shipParts->Find(id);
			if (!ais.IsNull())
			{
				_aisContext()->Remove(ais, Standard_False);
				if (!_enginePart().IsNull() && ais == _enginePart())
					_enginePart() = NULL;   // сброс мерцания двигателя, если сняли его
			}
			_shipParts->UnBind(id);
			_frameDirty++;
			return true;
		}

		// 1. Подгонка. Локальная трансформация части
		bool SetPartPlacement(int id, double dx, double dy, double dz,
			double yawDeg, double pitchDeg, double rollDeg)
		{
			//if (!_shipParts -> IsBound(id)) return false;
			const double d2r = M_PI / 180.0;

			gp_Trsf t;
			if (rollDeg != 0.0)	t.SetRotation(gp_Ax1(gp_Pnt(0, 0, 0), gp_Dir(0, 0, 1)), rollDeg * d2r);
			if (pitchDeg != 0.0) { gp_Trsf r; r.SetRotation(gp_Ax1(gp_Pnt(0, 0, 0), gp_Dir(1, 0, 0)), pitchDeg * d2r); t.PreMultiply(r); }
			if (yawDeg != 0.0) { gp_Trsf r; r.SetRotation(gp_Ax1(gp_Pnt(0, 0, 0), gp_Dir(0, 1, 0)), yawDeg * d2r); t.PreMultiply(r); }

			t.SetTranslationPart(gp_XYZ(dx, dy, dz));

			// NCollection_DataMap НЕ создаёт запись через operator() — только Bind().
			// Конфиг сохраняем всегда (части могут появиться позже), применяем
			// к объекту только если он уже на сцене.
			if (_fitTrsf->IsBound(id)) (*_fitTrsf)(id) = t;
			else _fitTrsf->Bind(id, t);

			if (_shipParts->IsBound(id))
				_shipParts->Find(id)->SetLocalTransformation(t);
			return true;
		}

		// 2. Покраска и материал. Цвет - оттенок, материал - блики.
		int MaterialFromName(const char* name)
		{
			// Регистронезависимое сравнение с Graphic3d_NOM_*
			if (_stricmp(name, "STEEL") == 0)          return Graphic3d_NOM_STEEL;
			if (_stricmp(name, "CHROME") == 0)         return Graphic3d_NOM_CHROME;
			if (_stricmp(name, "SHINY_PLASTIC") == 0)  return Graphic3d_NOM_SHINY_PLASTIC;
			return Graphic3d_NOM_PLASTIC;
		}

		bool SetPartColor(int id, double r, double g, double b, System::String^ material)
		{
			if (!_shipParts->IsBound(id)) return false;

			// managed String^ → нативная строка: тот же паттерн, что в LoadStepModel
			msclr::interop::marshal_context ctx;
			std::string mat = ctx.marshal_as<std::string>(material);

			if (id == 7)
			{
				_engineGlowR = r; _engineGlowG = g; _engineGlowB = b;
				_enginePart() = (*_shipParts)(id);
			}

			(*_shipParts)(id)->SetColor(Quantity_Color(r, g, b, Quantity_TOC_RGB));
			(*_shipParts)(id)->SetMaterial((Graphic3d_NameOfMaterial)MaterialFromName(mat.c_str()));
			return true;
		}

		// ═══════════════════════════════════════════════════════════════
		// БЛОК 15.1 ПУШКИ: ДУЛО
		// ═══════════════════════════════════════════════════════════════
		// Локальная точка вылета в системе координат ПУШКИ (после подгонки).
		// Пушка — та же часть корабля, что корма и крылья: LoadShipPart(11|12)
		// + SetPartPlacement. Офсет — куда «смотрит» ствол, C# подбирает его
		// в космопорте на глаз, вместе с подгонкой самой модели.
		void SetMuzzleOffset(int gunId, double dx, double dy, double dz)
		{
			(*_muzzleLocal)[gunId] = gp_XYZ(dx, dy, dz);

			System::Diagnostics::Debug::WriteLine(
				String::Format("[Muzzle] Set id={0} off=({1:F2},{2:F2},{3:F2})", gunId, dx, dy, dz));
		}

		// Мировая точка вылета: кадр корабля × подгоночная трансформация × офсет.
		// Вызывается C# в момент выстрела — один вызов, без пофреймового оверхеда.
		bool GetMuzzleWorld(int gunId,
			double headX, double headY, double headZ,
			double fx, double fy, double fz,
			double ux, double uy, double uz,
			double% wx, double% wy, double% wz)
		{
			auto it = _muzzleLocal->find(gunId);
			if (it == _muzzleLocal->end()) return false;
			if (!_fitTrsf->IsBound(gunId)) return false;

			gp_Trsf head = TrsfFromFrame(headX, headY, headZ, fx, fy, fz, ux, uy, uz);
			gp_Trsf full = head.Multiplied((*_fitTrsf)(gunId));

			double s = 1.0;
			auto gs = _gunScale->find(gunId);
			if (gs != _gunScale->end()) s = gs->second;
			
			gp_XYZ off = it->second * s;
			gp_Pnt p(off.X(), off.Y(), off.Z());
			p.Transform(full);

			wx = p.X(); wy = p.Y(); wz = p.Z();
			System::Diagnostics::Debug::WriteLine(
				String::Format("[Muzzle] Get id={0} world=({1:F2},{2:F2},{3:F2})", gunId, p.X(), p.Y(), p.Z()));
			return true;
		}

		// Направление ствола в мире: та же цепочка head × fit,
		// но применённая к локальной «вперёд» пушки (gp_Dir игнорирует перенос).
		bool GetMuzzleDir(int gunId,
			double headX, double headY, double headZ,
			double fx, double fy, double fz,
			double ux, double uy, double uz,
			double% dx, double% dy, double% dz)
		{
			if (!_fitTrsf->IsBound(gunId)) return false;

			gp_Trsf head = TrsfFromFrame(headX, headY, headZ, fx, fy, fz, ux, uy, uz);
			gp_Trsf full = head.Multiplied((*_fitTrsf)(gunId));

			gp_Dir d(0, 1, 0);        // локальная «вперёд» пушки
			d.Transform(full);

			dx = d.X(); dy = d.Y(); dz = d.Z();
			return true;
		}

		// ═══════════════════════════════════════════════════════════════
		// БЛОК 15.2 ПРИЦЕЛ
		// ═══════════════════════════════════════════════════════════════
		// 3D-кольцо на арене: показывает, куда попадёт снаряд. Одно кольцо,
		// две окружности крест-накрест — та же схема «живой» структуры,
		// что у ореолов кристаллов. Наклон осей на 45°, иначе вращение не видно.
		// Позицию каждый кадр двигает MoveCrosshair (C# / HudOverlay).
		void SetCrosshair(bool on, double x, double y, double z, double size)
		{
			if (!_crosshairOn)
			{
				// Построение только при первом включении — дальше только Display/Erase
				const double s45 = 0.7;
				static const double axes[2][3] = {
					{ 0.0, s45, s45 },
					{ s45, 0.0, s45 }
				};

				TopoDS_Compound ring;
				BRep_Builder bb;
				bb.MakeCompound(ring);
				for (int k = 0; k < 2; ++k)
				{
					gp_Ax2 ax(gp_Pnt(0, 0, 0), gp_Dir(axes[k][0], axes[k][1], axes[k][2]));
					bb.Add(ring, BRepBuilderAPI_MakeEdge(gp_Circ(ax, size)).Edge());
				}

				Handle(AIS_Shape) c = new AIS_Shape(ring);
				c->SetDisplayMode(0); // каркас — прицел не должен заслонять цель
				c->SetColor(Quantity_Color(1.00, 0.30, 0.25, Quantity_TOC_RGB)); // сигнальный красный
				_crosshair() = c;
			}
			_crosshairOn = on;

			if (_aisContext().IsNull() || _crosshair().IsNull()) return;

			if (on)
			{
				gp_Trsf trans;
				trans.SetTranslation(gp_Vec(gp_Pnt(0, 0, 0), gp_Pnt(x, y, z)));
				_crosshair()->SetLocalTransformation(trans);
				_aisContext()->Display(_crosshair(), Standard_False);
				_frameDirty++;
			}
			else
				_aisContext()->Erase(_crosshair(), Standard_False);
			_frameDirty++;

			_aisContext()->UpdateCurrentViewer();
		}

		// Перенос прицела без пересборки геометрии — вызывается каждый кадр.
		// UpdateCurrentViewer НЕ зовём — общий Redraw() кадра сделает своё
		void MoveCrosshair(double x, double y, double z)
		{
			if (!_crosshairOn || _crosshair().IsNull() || _aisContext().IsNull()) return;

			gp_Trsf trans;
			trans.SetTranslation(gp_Vec(gp_Pnt(0, 0, 0), gp_Pnt(x, y, z)));
			_crosshair()->SetLocalTransformation(trans);
			_frameDirty++;
		}

		// ═══════════════════════════════════════════════════════════════
		// БЛОК 15.3 Разработка лабиринт - спавн оружия и здоровья, перезарядка
		// ═══════════════════════════════════════════════════════════════
		

		// LEGACY: не вызывается. Спавн лабиринта идёт через BeginLabyrinth /
		// AddLabRing / FinishLabyrinth. Оставлен для истории — старая дуговая схема.
		// _labRings — vector<Handle(AIS_Shape)>, _labAxis — gp_Ax2 входа,
		// _labOpen — открыт ли лабиринт, _labOpenTime — когда открылся.
		void OpenLabyrinth(double x, double y, double z,
			double dirX, double dirY, double dirZ)
		{
			CloseLabyrinth();

			gp_Dir fwd(dirX, dirY, dirZ);
			//*_labAxis = gp_Ax2(gp_Pnt(x, y, z), fwd);
			gp_Dir upRef(0, 0, 1);
			if (abs(fwd.Z()) > 0.999) upRef = gp_Dir(0, 1, 0);
			gp_Dir right = fwd.Crossed(upRef);

			// Изгиб: коридор — дуга радиуса LabBendR. Центр дуги отложен
			// вбок от входа, каждое кольцо поворачивается вокруг него —
			// так касательная в точке кольца всегда смотрит по курсу дуги
			gp_Pnt center(x, y, z);
			gp_Pnt arcC = center.Translated(gp_Vec(right) * (-LabBendR));
			gp_Ax1 rotAxis(arcC, gp_Vec(upRef));

			for (int i = 0; i < LabRingCount; i++)
			{
				double ang = (i * LabSpacing) / LabBendR;   // длина дуги / радиус
				gp_Trsf rot;
				rot.SetRotation(rotAxis, ang);

				gp_Pnt ci = center.Transformed(rot);
				gp_Dir di = fwd.Transformed(rot);            // касательная дуги

				gp_Ax2 ringAxis(ci, di);
				BRepPrimAPI_MakeTorus mk(ringAxis, LabOuterR, LabTubeR);

				Handle(AIS_Shape) ring = new AIS_Shape(mk.Shape());
				if (i == 0)
				{
					// Врата — фиолет, чуть прозрачнее: приглашение внутрь
					ring->SetColor(Quantity_Color(0.55, 0.35, 0.95, Quantity_TOC_RGB));
					ring->SetTransparency(0.35);
				}
				else if (i == LabRingCount - 1)
				{
					// Выход — золото, самое плотное: его надо узнать издали
					ring->SetColor(Quantity_Color(1.00, 0.75, 0.20, Quantity_TOC_RGB));
					ring->SetTransparency(0.15);
				}
				else
				{
					// Труба — циан, тусклые звенья между вратами и выходом
					ring->SetColor(Quantity_Color(0.10, 0.80, 0.95, Quantity_TOC_RGB));
					ring->SetTransparency(0.55);
				}
				ring->SetDisplayMode(1);
				_aisContext()->Display(ring, Standard_False);
				_labRings->push_back(ring);
				_labPts->push_back(ci);
			}
			_labOpen = true;
			_frameDirty++;
		}

		void CloseLabyrinth()
		{
			for (auto& r : *_labRings)
				if (!r.IsNull() && !_aisContext().IsNull())
					_aisContext()->Erase(r, Standard_False);
			_labRings->clear();
			_labPts->clear();
			_labOpen = false;
			_frameDirty++;
		}


		//Детектор пролёта (он один на всех)
		//Работает для игрока и ботов одинаково — проверяем координату на оси коридора и радиус от оси :
		// Возвращает true, если объект прошёл коридор целиком: вошёл в первый
		// тор, вышел за последний, не выходя из трубы ни в одном кольце.
		// state сохраняется между кадрами по id игрока/бота — так детектор
		// не сработает от простого пролёта мимо торца.
		bool CheckLabyrinthPass(int objectId, double px, double py, double pz)
		{
			if (!_labOpen) return false;

			const int n = (int)_labPts->size();
			if (n < 2) return false;

			// Ближайшая точка ломаной: даёт и глубину (bestS), и отклонение (bestD)
			double bestD = 1e18, bestS = 0.0, s = 0.0;
			for (int i = 0; i < n - 1; ++i)
			{
				const gp_Pnt& a = (*_labPts)[i];
				const gp_Pnt& b = (*_labPts)[i + 1];
				gp_Vec ab(a, b);
				double len2 = ab.SquareMagnitude();
				double seg = std::sqrt(len2);
				gp_Vec ap(a, gp_Pnt(px, py, pz));
				double t = (len2 > 1e-12) ? ap.Dot(ab) / len2 : 0.0;
				t = max(0.0, min(1.0, t));
				gp_Pnt proj = a.Translated(ab * t);
				double d = proj.Distance(gp_Pnt(px, py, pz));
				if (d < bestD) { bestD = d; bestS = s + t * seg; }
				s += seg;
			}
			const double depth = s;                       // полная длина коридора
			const double corridorR = LabOuterR + 1.0;     // «труба» детектора
			const double endZone = LabSpacing * 1.5;   // «зона конца» коридора

			int& st = (*_labState)[objectId];
			if (bestD < corridorR)
			{
				if (st == 0)
				{
					// Вошёл в трубу у одного из концов — запоминаем, с какого
					if (bestS < endZone)                    st = 1;  // со входа
					else if (depth - bestS < endZone)       st = 2;  // с выхода
				}
				else if (st == 1 && depth - bestS < endZone)
				{
					st = 0; return true;    // прошёл вход→выход
				}
				else if (st == 2 && bestS < endZone)
				{
					st = 0; return true;    // прошёл выход→вход — тоже валидно
				}
			}
			else if (bestD > corridorR * 1.5)
				st = 0;                                 // отлетел в сторону — прогресс сгорает
			return false;
		}

		void BeginLabyrinth(int ringCount)
		{
			CloseLabyrinth();
			_labRingTotal = ringCount;
		}

		void AddLabRing(int index, double x, double y, double z,
			double dx, double dy, double dz)
		{
			gp_Pnt c(x, y, z);
			gp_Ax2 ringAxis(c, gp_Dir(dx, dy, dz));
			BRepPrimAPI_MakeTorus mk(ringAxis, LabOuterR, LabTubeR);

			Handle(AIS_Shape) ring = new AIS_Shape(mk.Shape());
			if (index == 0)
			{
				// Врата: тёмно-фиолет, глухая тьма входа
				ring->SetColor(Quantity_Color(0.30, 0.12, 0.55, Quantity_TOC_RGB));
				ring->SetTransparency(0.30);
			}
			else if (index == _labRingTotal - 1)
			{
				// Выход: бело-голубое свечение горизонта событий
				ring->SetColor(Quantity_Color(0.80, 0.88, 1.00, Quantity_TOC_RGB));
				ring->SetTransparency(0.10);
			}
			else
			{
				// Труба: почти чёрный индиго, читается только силуэтом
				ring->SetColor(Quantity_Color(0.08, 0.06, 0.18, Quantity_TOC_RGB));
				ring->SetTransparency(0.65);
			}
			ring->SetDisplayMode(1);
			_aisContext()->Display(ring, Standard_False);
			_labRings->push_back(ring);
			_labPts->push_back(c);
			_frameDirty++;
		}

		void FinishLabyrinth()
		{
			_labOpen = true;
			_frameDirty++;
		}

		void BeginPortal(int ringCount)
		{
			ClosePortal();
			_portalRingTotal = ringCount;
		}

		void AddPortalRing(int index, double x, double y, double z,
			double dx, double dy, double dz)
		{
			gp_Pnt c(x, y, z);
			gp_Ax2 ringAxis(c, gp_Dir(dx, dy, dz));
			BRepPrimAPI_MakeTorus mk(ringAxis, LabOuterR, LabTubeR);

			Handle(AIS_Shape) ring = new AIS_Shape(mk.Shape());
			if (index == 0)
			{
				// Врата: золото — приглашение, оружейный фиолет не перепутаешь
				ring->SetColor(Quantity_Color(1.00, 0.78, 0.20, Quantity_TOC_RGB));
				ring->SetTransparency(0.20);
			}
			else if (index == _portalRingTotal - 1)
			{
				// Выход: раскалённо-белый, самый плотный — свет изнутри
				ring->SetColor(Quantity_Color(1.00, 0.95, 0.75, Quantity_TOC_RGB));
				ring->SetTransparency(0.05);
			}
			else
			{
				// Труба: тёплый янтарь, приглушённый
				ring->SetColor(Quantity_Color(0.55, 0.35, 0.05, Quantity_TOC_RGB));
				ring->SetTransparency(0.60);
			}
			ring->SetDisplayMode(1);
			_aisContext()->Display(ring, Standard_False);
			_portalRings->push_back(ring);
			_portalPts->push_back(c);
			_frameDirty++;
		}

		void FinishPortal()
		{
			_portalOpen = true;
			_frameDirty++;
		}

		void ClosePortal()
		{
			for (auto& r : *_portalRings)
				if (!r.IsNull() && !_aisContext().IsNull())
					_aisContext()->Erase(r, Standard_False);
			_portalRings->clear();
			_portalPts->clear();
			_portalState->clear();      // прогресс пролёта сгорает вместе с порталом
			_portalOpen = false;
			_frameDirty++;
		}

		// Возвращает true, когда объект пролетел портал насквозь.
		// Стейт-машина та же, что у оружия, но стейт у портала свой
		bool CheckPortalPass(int objectId, double px, double py, double pz)
		{
			if (!_portalOpen) return false;

			const int n = (int)_portalPts->size();
			if (n < 2) return false;

			double bestD = 1e18, bestS = 0.0, s = 0.0;
			for (int i = 0; i < n - 1; ++i)
			{
				const gp_Pnt& a = (*_portalPts)[i];
				const gp_Pnt& b = (*_portalPts)[i + 1];
				gp_Vec ab(a, b);
				double len2 = ab.SquareMagnitude();
				double seg = std::sqrt(len2);
				gp_Vec ap(a, gp_Pnt(px, py, pz));
				double t = (len2 > 1e-12) ? ap.Dot(ab) / len2 : 0.0;
				t = max(0.0, min(1.0, t));
				gp_Pnt proj = a.Translated(ab * t);
				double d = proj.Distance(gp_Pnt(px, py, pz));
				if (d < bestD) { bestD = d; bestS = s + t * seg; }
				s += seg;
			}

			const double corridorR = LabOuterR + 1.0;
			const double endZone = LabSpacing * 1.5;
			const double depth = s;

			int& st = (*_portalState)[objectId];
			if (bestD < corridorR)
			{
				if (st == 0)
				{
					if (bestS < endZone)              st = 1;
					else if (depth - bestS < endZone) st = 2;
				}
				else if (st == 1 && depth - bestS < endZone) { st = 0; return true; }
				else if (st == 2 && bestS < endZone) { st = 0; return true; }
			}
			else if (bestD > corridorR * 1.5)
				st = 0;
			return false;
		}

		// ═══════════════════════════════════════════════════════════════
		// БЛОК 15.4 Разработка космопорт - предпросмотр
		// ═══════════════════════════════════════════════════════════════
		// Цвет хвоста по умолчанию для будущих AddSegment
		void SetTailColor(double r, double g, double b)
		{
			_tailR = r; _tailG = g; _tailB = b;
		}

		// Перекрасить уже стоящий на сцене сегмент (Космопорт)
		void SetSegmentColor(int index, double r, double g, double b)
		{
			if (index < 0 || index >= (int)_snakeSegments->size()) return;
			if ((*_snakeSegments)[index].IsNull()) return;
			(*_snakeSegments)[index]->SetColor(Quantity_Color(r, g, b, Quantity_TOC_RGB));
		}

		// Картинка мастерской фоном сцены
		void SetBackgroundImage(System::String^ path)
		{
			if (_view().IsNull()) return;
			msclr::interop::marshal_context ctx;
			std::string nativePath = ctx.marshal_as<std::string>(path);

			// Сигнатура: (Standard_CString FileName, Aspect_FillMethod FillStyle, Standard_Boolean ToUpdate)
			_view()->SetBackgroundImage(nativePath.c_str(), Aspect_FM_STRETCH, Standard_True);
		}

		// Поставить камеру на дистанцию distFactor * габарит сборки от центра,
		// повернуть ракурс на 45 градусов по часовой и сдвинуть корабль чуть левее
		void FitShipClose(double distFactor, double shiftLeft)
		{
			if (_view().IsNull() || _shipParts->IsEmpty()) return;

			Bnd_Box box;
			for (NCollection_DataMap<int, Handle(AIS_Shape)>::Iterator it(*_shipParts); it.More(); it.Next())
				if (!it.Value().IsNull())
					BRepBndLib::Add(it.Value()->Shape(), box);

			if (box.IsVoid()) return;
			Standard_Real xmin, ymin, zmin, xmax, ymax, zmax;
			box.Get(xmin, ymin, zmin, xmax, ymax, zmax);
			Standard_Real size = (std::max)(xmax - xmin, (std::max)(ymax - ymin, zmax - zmin));

			gp_Pnt center((xmin + xmax) / 2, (ymin + ymax) / 2, (zmin + zmax) / 2);

			gp_Dir dir(0, 1, 0.45);
			gp_Trsf rot;
			rot.SetRotation(gp_Ax1(gp_Pnt(0, 0, 0), gp_Dir(0, 0, 1)), -M_PI / 4.0);
			dir.Transform(rot);

			// «Право» экрана: вектор взгляда × вертикаль
			gp_Vec right = gp_Vec(dir).Crossed(gp_Vec(0, 0, 1));
			right.Normalize();

			// Сдвигаем и точку прицела, и камеру на одну и ту же величину —
			// корабль уходит влево, оставаясь на той же дистанции
			gp_Vec shift = right * (size * shiftLeft);
			gp_Pnt at = center.XYZ() + shift.XYZ();
			gp_Pnt eye = center.XYZ() + dir.XYZ() * (size * distFactor) + shift.XYZ();

			_view()->SetEye(eye.X(), eye.Y(), eye.Z());
			_view()->SetAt(at.X(), at.Y(), at.Z());
			_view()->Invalidate();
		}

		// ═══════════════════════════════════════════════════════════════
		// БЛОК 16. ОТЛАДКА
		// ═══════════════════════════════════════════════════════════════
		//Отладочное
		property int SuperCount
		{
			int get()
			{
				if (_superCrystals == nullptr) return 0;
				return (int)_superCrystals->size();
			}
		}

		property int CrystalTriangleCount
		{
			int get()
			{
				TopoDS_Shape* m = GetModel(2);
				if (m == nullptr) return 0;

				int total = 0;
				for (TopExp_Explorer ex(*m, TopAbs_FACE); ex.More(); ex.Next())
				{
					TopLoc_Location loc;
					const Handle(Poly_Triangulation)& tri =
						BRep_Tool::Triangulation(TopoDS::Face(ex.Current()), loc);
					if (!tri.IsNull()) total += tri->NbTriangles();
				}
				return total;   // треугольников в ОДНОМ кристалле
			}
		}
		property int InteractiveObjectCount
		{
			int get()
			{
				if (_aisContext().IsNull()) return 0;
				AIS_ListOfInteractive lst;
				_aisContext()->DisplayedObjects(lst);
				return (int)lst.Size();
			}
		}

		// Ореол всегда уходит в слой гало — независимо от места создания
		void ShowHalo(const Handle(AIS_Shape)& h)
		{
			if (h.IsNull() || _aisContext().IsNull()) return;
			if (_haloLayer >= 0) h->SetZLayer(_haloLayer);
			_aisContext()->Display(h, Standard_False);
		}

		// Ревизия сцены: по каждому хранилищу считаем живые шейпы.
		// Сумма должна совпадать с реальным числом отображённых объектов;
		// расхождение — фантомы, и сразу видно, из какого блока они.
		void AuditScene()
		{
			if (_aisContext().IsNull()) return;
			AIS_ListOfInteractive objs;
			_aisContext()->DisplayedObjects(objs);
			int scene = objs.Size();

			int segPlayer = 0, segBots = 0;
			const int kBotBase = 10000;
			for (size_t i = 0; i < _snakeSegments->size(); ++i)
			{
				if ((*_snakeSegments)[i].IsNull()) continue;
				if (i < (size_t)kBotBase) ++segPlayer; else ++segBots;
			}

			int shipParts = 0;
			for (NCollection_DataMap<int, Handle(AIS_Shape)>::Iterator it(*_shipParts);
				it.More(); it.Next()) ++shipParts;

			// Стены/сетка/подсветка живут в векторах и после Erase —
			// честный счёт только через IsDisplayed.
			int walls = 0, grid = 0, hl = 0;
			for (auto& w : *_walls)
				if (!w.IsNull() && _aisContext()->IsDisplayed(w)) ++walls;
			for (auto& g : *_grid)
				if (!g.IsNull() && _aisContext()->IsDisplayed(g)) ++grid;
			for (auto& kv : *_highlights)
				if (!kv.second.IsNull() && _aisContext()->IsDisplayed(kv.second)) ++hl;

			System::Diagnostics::Trace::WriteLine(System::String::Format(
				"[Аудит] сцена: {0} | игрок: {1} | боты: {2} | части: {3} | "
				"крист: {4} | ореолы: {5} | супер: {6} | обол: {7} | "
				"мины: {8} | снаряды: {9} | щиты: {10} | бусты: {11} | "
				"пикапы: {12} | стены: {13} | сетка: {14} | подсветка: {15}",
				scene, segPlayer, segBots, shipParts,
				CountAlive(_crystals),		CountAlive(_crystalHalos),
				CountAlive(_superCrystals), CountAlive(_superSpheres),
				CountAlive(_mines),			CountAlive(_projectiles),
				CountAlive(_shields) +		CountAlive(_shieldShells),
				CountAlive(_boosts) +		CountAlive(_boostShells),
				CountAlive(_weapons) +		CountAlive(_weaponShells),
				walls, grid, hl));
		}

		// Слои ботов для изоляции дефекта. layer: 0 — сегменты, 1 — корабли, 2 — ореолы
		void ShowBotLayer(int layer, bool on)
		{
			switch (layer)
			{
			case 0:   // сегменты ботов: блоки 10000+botId*512
				for (int b = 0; b < 4; ++b)
				{
					int baseId = 10000 + b * 512;
					int hidden = 0, beyond = 0;
					for (int i = baseId; i < (int)_snakeSegments->size(); ++i)
					{
						if ((*_snakeSegments)[i].IsNull()) continue;
						if (i < baseId + 512) ++hidden;
						else                  ++beyond;
					}
					System::Diagnostics::Trace::WriteLine(System::String::Format(
						"[ShowBotLayer] бот {0}: скрыто {1}, вне блока {2}", b, hidden, beyond));
					for (int i = baseId; i < baseId + 512 && i < (int)_snakeSegments->size(); ++i)
					{
						if ((*_snakeSegments)[i].IsNull()) continue;
						if (on) _aisContext()->Display((*_snakeSegments)[i], Standard_False);
						else    _aisContext()->Erase((*_snakeSegments)[i], Standard_False);
					}
				}
				break;

			case 1:   // корабли ботов: части с id >= 60
				for (NCollection_DataMap<int, Handle(AIS_Shape)>::Iterator it(*_shipParts);
					it.More(); it.Next())
				{
					if (it.Key() < 60) continue;
					if (on) _aisContext()->Display(it.Value(), Standard_False);
					else    _aisContext()->Erase(it.Value(), Standard_False);
				}
				break;

			case 2:   // ореолы ботов (щит/буст)
				for (int b = 0; b < (int)_botShieldHalo->size(); ++b)
				{
					if (!(*_botShieldHalo)[b].IsNull())
					{
						if (on) _aisContext()->Display((*_botShieldHalo)[b], Standard_False);
						else    _aisContext()->Erase((*_botShieldHalo)[b], Standard_False);
					}
					if (b < (int)_botBoostHalo->size() && !(*_botBoostHalo)[b].IsNull())
					{
						if (on) _aisContext()->Display((*_botBoostHalo)[b], Standard_False);
						else    _aisContext()->Erase((*_botBoostHalo)[b], Standard_False);
					}
				}
				break;
			}
			_aisContext()->UpdateCurrentViewer();
		}

		// ═══════════════════════════════════════════════════════════════
		// ТЕСТ: скрытие только головных слотов ботов (клавиша 6)
		// ═══════════════════════════════════════════════════════════════
		void HideBotNecks()
		{
			if (_aisContext().IsNull()) return;

			for (int b = 0; b < 4; ++b)
			{
				int headSlot = 10000 + b * 512;
				if (headSlot >= (int)_snakeSegments->size()) continue;
				if ((*_snakeSegments)[headSlot].IsNull()) continue;

				_aisContext()->Erase((*_snakeSegments)[headSlot], Standard_False);
				System::Diagnostics::Trace::WriteLine(System::String::Format(
					"[Test] спрятана шея бота {0} (слот {1})", b, headSlot));
			}
			_aisContext()->UpdateCurrentViewer();
		} 
		// Тест: вернуть шеи ботов на сцену (после повторного нажатия 6)
		void ShowBotNecks()
		{
			if (_aisContext().IsNull()) return;

			for (int b = 0; b < 4; ++b)
			{
				int headSlot = 10000 + b * 512;
				if (headSlot >= (int)_snakeSegments->size()) continue;
				if ((*_snakeSegments)[headSlot].IsNull()) continue;

				_aisContext()->Display((*_snakeSegments)[headSlot], Standard_False);
				System::Diagnostics::Trace::WriteLine(System::String::Format(
					"[Test] шея бота {0} (слот {1}) возвращена", b, headSlot));
			}
			_aisContext()->UpdateCurrentViewer();
		}

		// ═══════════════════════════════════════════════════════════════
		// ТЕСТ: голый UpdateCurrentViewer (клавиша 5)
		// ═══════════════════════════════════════════════════════════════
		void UpdateViewerOnly()
		{
			if (_aisContext().IsNull()) return;
			_aisContext()->UpdateCurrentViewer();
			System::Diagnostics::Trace::WriteLine(
				"[Test] UpdateCurrentViewer вызван вручную");
		}

		// ═══════════════════════════════════════════════════════════════
		// ДИАГНОСТИКА: атрибуты всех живых сегментов ботов (клавиша 4)
		// ═══════════════════════════════════════════════════════════════
		void DumpSegmentAspects()
		{
			if (_aisContext().IsNull()) return;

			int dumped = 0;
			for (int id = 10000; id < 10000 + 4 * 512; ++id)
			{
				if (id >= (int)_snakeSegments->size()) break;
				if ((*_snakeSegments)[id].IsNull()) continue;
				if (!_aisContext()->IsDisplayed((*_snakeSegments)[id])) continue;

				Handle(AIS_Shape) s = (*_snakeSegments)[id];
				Standard_Integer offMode = 0;
				Standard_ShortReal offFactor = 0.f, offUnits = 0.f;
				s->Attributes()->ShadingAspect()->Aspect()->PolygonOffsets(
					offMode, offFactor, offUnits);

				System::Diagnostics::Trace::WriteLine(System::String::Format(
					"[Aspects] сег {0}: слой={1} прозр={2:F2} offMode={3} offF={4:F1} offU={5:F1}",
					id, (int)s->ZLayer(), s->Transparency(), offMode, offFactor, offUnits));
				++dumped;
			}
			System::Diagnostics::Trace::WriteLine(System::String::Format(
				"[Aspects] всего: {0}", dumped));
		}

		void LogCullStats()
		{
			long now = Environment::TickCount64;
			if (_cullLastMs == 0) { _cullLastMs = now; return; }
			if (now - _cullLastMs < 1000) return;
			_cullLastMs = now;
			int real = 0;
			for (auto h : *_snakeSegments) if (!h.IsNull()) real++;
			System::Diagnostics::Trace::WriteLine(
				System::String::Format("[Cull] Erase={0} | Display={1} | реальных={2} (вектор={3})",
					_cullErased, _cullShown, real, (int)_segVisible->size()));
			_cullErased = 0;
			_cullShown = 0;
		}

		// ═══════════════════════════════════════════════════════════════
		// ТЕСТ: снять polygon offset со всех живых сегментов (клавиша 3)
		// ═══════════════════════════════════════════════════════════════
		void ClearSegmentOffsets()
		{
			if (_aisContext().IsNull()) return;

			int fixed = 0;
			for (int id = 10000; id < 10000 + 4 * 512; ++id)
			{
				if (id >= (int)_snakeSegments->size()) break;
				if ((*_snakeSegments)[id].IsNull()) continue;
				if (!_aisContext()->IsDisplayed((*_snakeSegments)[id])) continue;

				(*_snakeSegments)[id]->SetPolygonOffsets(0, 0.f, 0.f);
				_aisContext()->Redisplay((*_snakeSegments)[id], Standard_False);
				++fixed;
			}
			_aisContext()->UpdateCurrentViewer();
			System::Diagnostics::Trace::WriteLine(System::String::Format(
				"[Test] офсеты сняты у {0} сегментов", fixed));
		}

		void PickHole(int x, int y)
		{
			if (_aisContext().IsNull() || _view().IsNull()) return;

			_aisContext()->MoveTo(x, y, _view(), Standard_False);
			_aisContext()->InitDetected();

			int found = 0;
			while (_aisContext()->MoreDetected())
			{
				Handle(SelectMgr_EntityOwner) owner = _aisContext()->DetectedCurrentOwner();
				_aisContext()->NextDetected();
				if (owner.IsNull()) continue;

				Handle(AIS_InteractiveObject) obj =
					Handle(AIS_InteractiveObject)::DownCast(owner->Selectable());
				if (obj.IsNull()) continue;

				System::String^ kind = nullptr;

				int nSeg = static_cast<int>(_snakeSegments->size());
				for (int s = 0; s < nSeg; ++s)
					if (!(*_snakeSegments)[s].IsNull() && (*_snakeSegments)[s] == obj)
					{
						kind = (s < 10000) ?
							System::String::Format("сегмент игрока {0}", s) :
							System::String::Format("сегмент бота {0}", s);
						break;
					}

				if (kind == nullptr)
				{
					// Глаз камеры: точка отсчёта для «части улетела или на месте»
					gp_Pnt eyeP = _view()->Camera()->Eye();
					System::Diagnostics::Trace::WriteLine(System::String::Format(
						"[Parts] глаз камеры=({0:F1},{1:F1},{2:F1})",
						eyeP.X(), eyeP.Y(), eyeP.Z()));

					// Корпус игрока вокруг глаза: кто из ближних сегментов на месте,
					// кто стёрт, кто закреплён пином
					int nSeg = static_cast<int>(_snakeSegments->size());
					for (int s = 0; s < nSeg && s < 50; ++s)
					{
						if ((*_snakeSegments)[s].IsNull()) continue;

						gp_Pnt sp((*_positions)[s].X(), (*_positions)[s].Y(), (*_positions)[s].Z());
						double d = sp.Distance(eyeP);
						if (d > 15.0) continue;

						bool disp = _aisContext()->IsDisplayed((*_snakeSegments)[s]);
						bool pin = IsPinned(s);
						System::Diagnostics::Trace::WriteLine(System::String::Format(
							"[Seg] сегмент {0}: {1}{2} | pos=({3:F1},{4:F1},{5:F1}) | до глаза={6:F1}",
							s, disp ? "показан" : "СТЁРТ", pin ? " | ПИН" : "",
							sp.X(), sp.Y(), sp.Z(), d));
					}

					NCollection_DataMap<int, Handle(AIS_Shape),
						NCollection_DefaultHasher<int>>::Iterator pit(*_shipParts);
					for (; pit.More(); pit.Next())
					{
						if (pit.Value().IsNull()) continue;
						bool disp = _aisContext()->IsDisplayed(pit.Value());

						const gp_Trsf& tr = pit.Value()->LocalTransformation();
						gp_XYZ pos = tr.TranslationPart();

						double dx = pos.X() - eyeP.X();
						double dy = pos.Y() - eyeP.Y();
						double dz = pos.Z() - eyeP.Z();
						double dist = std::sqrt(dx * dx + dy * dy + dz * dz);

						System::Diagnostics::Trace::WriteLine(System::String::Format(
							"[Parts] часть {0}: {1} | сдвиг=({2:F1},{3:F1},{4:F1}) | до глаза={5:F1}",
							pit.Key(), disp ? "показана" : "СТЁРТА",
							pos.X(), pos.Y(), pos.Z(), dist));
					}
				}

				if (kind == nullptr)
				{
					kind = DumpObjectIdentity(obj);
				}

				System::Diagnostics::Trace::WriteLine(System::String::Format(
					"[Pick] точка ({0},{1}): {2}", x, y, kind));
				++found;
			}
			if (found == 0)
				System::Diagnostics::Trace::WriteLine(
					"[Pick] пусто: луч ушёл в небо — в этот момент ближней стенки корпуса под курсором нет");

			DumpOrphans();
		}

		// Класс и мировое положение объекта — звезда или сирота станут различимы
		System::String^ DumpObjectIdentity(const Handle(AIS_InteractiveObject)& obj)
		{
			Handle(AIS_Shape) sh = Handle(AIS_Shape)::DownCast(obj);
			if (sh.IsNull())
				return System::String::Format("не-AIS_Shape: {0}",
					gcnew System::String(obj->DynamicType()->Name()));

			Bnd_Box box;
			BRepBndLib::Add(sh->Shape(), box);
			if (box.IsVoid())
				return "AIS_Shape с пустым bbox";

			Standard_Real xmin, ymin, zmin, xmax, ymax, zmax;
			box.Get(xmin, ymin, zmin, xmax, ymax, zmax);

			// AIS держит трансформацию отдельно от шейпа: Bnd_Box трансформировать
			// не умеет — протаскиваем все 8 углов рамки через LocalTransformation.
			// Тождественную трансформацию не проверяем (нет IsIdentity в сборке) —
			// p.Transform() с единичной матрицей дешевле, чем спор с компилятором.
			const gp_Trsf& trsf = sh->LocalTransformation();
			double bxmin = 1e18, bymin = 1e18, bzmin = 1e18;
			double bxmax = -1e18, bymax = -1e18, bzmax = -1e18;
			for (int i = 0; i < 8; ++i)
			{
				gp_Pnt p(i & 1 ? xmax : xmin, i & 2 ? ymax : ymin, i & 4 ? zmax : zmin);
				p.Transform(trsf);
				if (p.X() < bxmin) bxmin = p.X();
				if (p.X() > bxmax) bxmax = p.X();
				if (p.Y() < bymin) bymin = p.Y();
				if (p.Y() > bymax) bymax = p.Y();
				if (p.Z() < bzmin) bzmin = p.Z();
				if (p.Z() > bzmax) bzmax = p.Z();
			}

			double cx = 0.5 * (bxmin + bxmax);
			double cy = 0.5 * (bymin + bymax);
			double cz = 0.5 * (bzmin + bzmax);
			double dist = std::sqrt(cx * cx + cy * cy + cz * cz);

			return System::String::Format(
				"AIS_Shape ptr=0x{0:X} центр=({1:F1},{2:F1},{3:F1}) габариты=({4:F2}x{5:F2}x{6:F2}) Rцентра={7:F1}",
				System::IntPtr(sh.get()),
				cx, cy, cz,
				bxmax - bxmin, bymax - bymin, bzmax - bzmin, dist);
		}

		// Полный пересчёт: все показанные объекты контекста против наших реестров.
		// Неопознанные — с положением и габаритами: сироты найдём мгновенно.
		void DumpOrphans()
		{
			if (_aisContext().IsNull()) return;

			AIS_ListOfInteractive lst;
			_aisContext()->DisplayedObjects(lst);

			int total = 0, orphan = 0;
			for (AIS_ListIteratorOfListOfInteractive it(lst); it.More(); it.Next())
			{
				++total;
				Handle(AIS_InteractiveObject) obj = it.Value();
				bool known = false;

				int nSeg = static_cast<int>(_snakeSegments->size());
				for (int s = 0; s < nSeg && !known; ++s)
					known = !(*_snakeSegments)[s].IsNull() && (*_snakeSegments)[s] == obj;

				if (!known)
				{
					NCollection_DataMap<int, Handle(AIS_Shape),
						NCollection_DefaultHasher<int>>::Iterator itp(*_shipParts);
					for (; itp.More() && !known; itp.Next())
						known = !itp.Value().IsNull() && itp.Value() == obj;
				}

				if (!known)
				{
					++orphan;
					System::Diagnostics::Trace::WriteLine(System::String::Format(
						"[Orphan] #{0}/{1}: {2}", orphan, total, DumpObjectIdentity(obj)));
				}
			}
			System::Diagnostics::Trace::WriteLine(System::String::Format(
				"[Orphan] всего показано: {0} | сирот: {1}", total, orphan));
		}
	};
}

namespace
{
	// Подсчёт живых (не null) шейпов в векторе. Свободная функция вне
	// managed-класса: локальные типы и лямбды внутри managed-методов
	// запрещены в C++/CLI.
	int CountAlive(const std::vector<Handle(AIS_Shape)>* v)
	{
		int n = 0;
		for (auto& h : *v) if (!h.IsNull()) ++n;
		return n;
	}	
}