from __future__ import annotations

from typing import Literal

from pydantic import BaseModel, Field

BuyType = Literal["eco", "force", "full", "save", "semi", "pistol"]
Intent = Literal[
    "goto", "hold", "hold_bomb", "push", "retreat", "plant", "defuse", "save",
    "flash", "smoke", "molly", "buy", "regroup",
]
Side = Literal["T", "CT"]


class Edge(BaseModel):
    to: str
    cost: float = 1.0
    exposure: float = 0.0


class MapNode(BaseModel):
    id: str
    callout: str
    pos: list[float] | None = None
    kind: str = "route"
    neighbors: list[Edge] = Field(default_factory=list)


class Seen(BaseModel):
    """Что бот видит прямо сейчас (враг в поле зрения с прямой видимостью)."""

    kind: str = "enemy"
    node: str = ""
    dist: int = 0
    weapon: str = ""


class Player(BaseModel):
    nades: list[str] = Field(default_factory=list)      # гранаты в инвентаре: smoke / flash / he / molly / decoy
    primary: str = ""
    secondary: str = ""
    grenades: dict[str, int] = Field(default_factory=dict)   # {"smoke": 1, "flash": 2}
    has_c4: bool = False
    has_kit: bool = False
    reserve: int = 0
    bomb_dist: int = -1          # расстояние до заложенной бомбы (−1 — не заложена)
    nade_queue: list[str] = Field(default_factory=list) # уже заказанные, но ещё не брошенные ("smoke->a_cross")
    sees: list[Seen] = Field(default_factory=list)
    facing: str = ""
    engaged: bool = False
    kills: int = 0
    deaths: int = 0
    id: str
    name: str = ""
    role: str = "rifler"
    hp: int = 100
    armor: int = 0
    helmet: bool = False
    weapon: str = "ak47"
    ammo: int = 30
    money: int = 0
    node: str = ""
    node_dist: float = -1.0
    pos: list[float] | None = None
    task: str | None = None
    status: str = "idle"
    alive: bool = True


class Contact(BaseModel):
    kind: str = "seen"
    node: str
    count: int = 1
    age: float = 0.0
    confidence: float = 1.0
    by: str | None = None


class Bomb(BaseModel):
    state: Literal["carried", "dropped", "planted", "defused", "exploded", "none"] = "none"
    carrier: str | None = None
    site: str | None = None
    timer: float | None = None
    node: str | None = None


class Score(BaseModel):
    t: int = 0
    ct: int = 0


class Team(BaseModel):
    money: int = 0
    alive: int = 0
    players: list[Player] = Field(default_factory=list)


class Knowledge(BaseModel):
    contacts: list[Contact] = Field(default_factory=list)
    control: dict[str, str] = Field(default_factory=dict)


class GameEvent(BaseModel):
    type: str
    by: str | None = None
    node: str | None = None
    count: int | None = None
    text: str | None = None


class Smoke(BaseModel):
    node: str = ""
    age: float = 0.0


class NadeCmd(BaseModel):
    """Команда на бросок: рефлекс сам идёт на позицию, достаёт гранату, наводится и бросает."""

    model_config = {"populate_by_name": True}

    to: str
    type: str = "smoke"                      # smoke | flash | he | molly | decoy
    target: str | None = None                # куда должна упасть (нода)
    from_: str | None = Field(default=None, alias="from")   # откуда бросать (нода); None — оттуда, где стоит
    yaw: float | None = None                 # сложный режим: явный лайнап
    pitch: float | None = None
    turn: float | None = None                # доворот в градусах относительно направления на target
    tilt: float | None = None                # наклон в градусах относительно направления на target
    power: str = "full"                      # full (ЛКМ) | mid (ЛКМ+ПКМ) | short (ПКМ)
    jump: bool = False
    run: bool = False
    turn_away: bool = True
    note: str | None = None


class Snapshot(BaseModel):
    round_serial: int = 0
    smokes: list[Smoke] = Field(default_factory=list)   # активные дымы (видны всем)
    tick: int = 0
    round: int = 1
    phase: str = "freeze"
    time: float = 0.0
    time_left: float | None = None
    side: Side = "T"
    score: Score = Field(default_factory=Score)
    bomb: Bomb = Field(default_factory=Bomb)
    team: Team = Field(default_factory=Team)
    knowledge: Knowledge = Field(default_factory=Knowledge)
    events: list[GameEvent] = Field(default_factory=list)
    enemies_alive: int = -1      # сколько врагов живо (в CS это видно на HUD); -1 — неизвестно
    max_rounds: int = 0
    rounds_left: int = 0         # сколько раундов осталось сыграть, включая текущий
    last_round_first_half: bool | None = None
    loss_ends_match: bool | None = None


class Strat(BaseModel):
    name: str
    site: Literal["A", "B", "mid", "split"]
    execute_at: float | None = None
    style: str = "default"


class Order(BaseModel):
    to: str
    intent: Intent
    node: str
    watch: list[str] = Field(default_factory=list)
    look: str | None = None          # форсированный взгляд на ноду (LLM: «повернись туда»)
    deadline: float | None = None
    note: str | None = None
    constraint: str | None = None
    walk: bool = False           # тихая ходьба до цели (рефлекс замедляет движение)


class Plan(BaseModel):
    round_serial: int = 0
    round: int
    buy: BuyType
    strat: Strat
    orders: list[Order]
    say: str = ""
    update: bool = False      # корректировка в ходе раунда (audible): закуп не трогаем, меняем только перечисленных
    nades: list[NadeCmd] = Field(default_factory=list)   # броски гранат (команды агента)
    speaker: str = ""         # кто говорит (id агента), если это реплика/решение одного бота
    to: str = "all"           # кому адресована реплика
    ask: dict | None = None   # просьба конкретному напарнику {"to","what","where"} — уходит ему через хаб
    kind: str = "info"        # info | ask | reply | praise | scold | plan
    learned: str = ""         # капитан: что учёл из памяти матча (поле обязательное — заставляет прочитать playbook)
    buy_items: list[str] = Field(default_factory=list)   # личный закуп агента на freeze
